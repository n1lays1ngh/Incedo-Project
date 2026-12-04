using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Bank.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Bank.Application;

/* ---------- Provider interfaces (implemented in Infrastructure) ---------- */

/// <summary>A label with the model's probability for it (null when the provider gave none).</summary>
public record LabelScore(string Label, double? Probability);

public record TicketDecision(LabelScore Sentiment, LabelScore Category, IReadOnlyList<LabelScore> Actions);

/// <summary>Sentiment, category and next-best actions, each with a probability. Jev by default; Gemini as a fallback.</summary>
public interface IDecisionModel
{
    string Name { get; }
    Task<TicketDecision> DecideAsync(string maskedState, CancellationToken ct);
}

public record TicketDraft(string Summary, string DraftReply);

/// <summary>Writes the 2–3 sentence summary and the draft reply. Gemini Flash-Lite.</summary>
public interface ILlmClient
{
    string Name { get; }
    Task<TicketDraft> SummarizeAndDraftAsync(string maskedState, CancellationToken ct);
}

/// <summary>A provider failure with a short, safe reason. Permanent failures (e.g. no API key) are not retried.</summary>
public class AiProviderException(string reason, bool permanent = false, Exception? inner = null) : Exception(reason, inner)
{
    public string Reason { get; } = reason;
    public bool Permanent { get; } = permanent;
}

/* ---------- Use case ---------- */

public sealed class AiAssistService(IAppDb db, IDecisionModel decisions, ILlmClient writer, ILogger<AiAssistService> logger)
{
    public static readonly TimeSpan DecisionTimeout = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan WriterTimeout = TimeSpan.FromSeconds(10);
    private const int MaxMessages = 20;
    private const int MaxMessageChars = 2000;
    private const int MaxReasonChars = 300;

    /// <summary>POST /agent/tickets/{id}/analyze. Never sends anything to the customer.</summary>
    public async Task<AiSuggestionResponse> AnalyzeAsync(Guid agentId, Guid ticketId, CancellationToken ct)
    {
        var ticket = await db.Tickets.AsNoTracking().Include(t => t.Messages)
            .FirstOrDefaultAsync(t => t.Id == ticketId, ct) ?? throw Errors.NotFound("Ticket not found.");

        var apps = await db.Applications.AsNoTracking()
            .Where(a => a.CustomerId == ticket.CustomerId)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new { a.Id, Product = a.Product!.Name, a.Product.Code, a.Status, a.RejectionCategory, a.RejectionReason, a.CreatedAt })
            .ToListAsync(ct);
        var appIds = apps.Select(a => a.Id).ToList();

        // The officer's reason for "action required" lives in the status history; the latest one counts.
        var actionReasons = (await db.ApplicationStatusHistory.AsNoTracking()
                .Where(h => appIds.Contains(h.ApplicationId) && h.ToStatus == ApplicationStatus.ActionRequired)
                .Select(h => new { h.ApplicationId, h.Reason, h.At })
                .ToListAsync(ct))
            .GroupBy(h => h.ApplicationId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.At).First().Reason);

        // Customer KYC and loan salary slips; after a re-upload only the newest document of each kind counts.
        var documents = (await db.KycDocuments.AsNoTracking()
                .Where(d => d.CustomerId == ticket.CustomerId)
                .Select(d => new { d.ApplicationId, d.Type, d.Status, d.RejectReason, d.UploadedAt })
                .ToListAsync(ct))
            .GroupBy(d => (d.ApplicationId, d.Type))
            .Select(g => g.OrderByDescending(d => d.UploadedAt).First())
            .ToList();

        var kyc = documents.Where(d => d.ApplicationId is null)
            .Select(d => new KycFact(d.Type.ToString(), d.Status.ToString(), Rejected(d.Status, d.RejectReason)))
            .ToList();
        var applications = apps.Select(a =>
        {
            string? reason = a.Status switch
            {
                ApplicationStatus.Rejected => a.RejectionCategory is { } c ? $"{c}: {a.RejectionReason}" : a.RejectionReason,
                ApplicationStatus.ActionRequired => actionReasons.GetValueOrDefault(a.Id),
                _ => null,
            };
            string? slip = null;
            if (a.Code == ProductCodes.Loan)
            {
                var doc = documents.FirstOrDefault(d => d.ApplicationId == a.Id && d.Type == KycDocumentType.SalarySlip);
                slip = doc is null ? "not uploaded" : Words(doc.Status.ToString());
                if (Rejected(doc?.Status, doc?.RejectReason) is { } why) slip += $" (reason: {Clip(why)})";
            }
            return new ApplicationFact(a.Product, a.Status.ToString(), a.CreatedAt, a.Id == ticket.ApplicationId,
                string.IsNullOrWhiteSpace(reason) ? null : Clip(reason), slip);
        }).ToList();

        // 1–2. Load context and mask PII before anything leaves the server.
        var state = BuildState(ticket, applications, kyc);

        // 3. Both providers in parallel, each with its own timeout and one retry, failures captured separately.
        var total = Stopwatch.StartNew();
        var decisionTask = RunAsync("decision", decisions.Name, c => decisions.DecideAsync(state, c), DecisionTimeout, ct);
        var writerTask = RunAsync("writer", writer.Name, c => writer.SummarizeAndDraftAsync(state, c), WriterTimeout, ct);
        await Task.WhenAll(decisionTask, writerTask);
        var decision = decisionTask.Result;
        var draft = writerTask.Result;

        var decisionValue = decision.Value;
        var decisionError = decision.Error;
        if (decisionValue is not null && !IsValid(decisionValue))
        {
            decisionValue = null;
            decisionError = "invalid_response";
        }

        var draftValue = draft.Value is { } d && !string.IsNullOrWhiteSpace(d.DraftReply) ? d : null;
        var writerError = draft.Error ?? (draft.Value is not null && draftValue is null ? "invalid_response" : null);

        // 4. Confidence rule.
        var actions = decisionValue?.Actions.OrderByDescending(a => a.Probability ?? 0).ToList() ?? [];
        var (low, _) = decisionValue is null
            ? (false, (IReadOnlyList<string>)[])
            : TicketDecisionSchema.Evaluate(decisionValue.Category.Probability, actions.Select(a => (a.Label, a.Probability)));

        // 5. Save, including latency, then return. Prompt text is not stored.
        var suggestion = new AiSuggestion
        {
            TicketId = ticket.Id,
            AgentId = agentId,
            Summary = draftValue?.Summary.Trim(),
            DraftReply = draftValue?.DraftReply.Trim(),
            Sentiment = decisionValue?.Sentiment.Label,
            SentimentScore = decisionValue?.Sentiment.Probability,
            Category = decisionValue?.Category.Label,
            CategoryScore = decisionValue?.Category.Probability,
            Actions = decisionValue is null ? null : JsonSerializer.Serialize(actions.Select(a => new StoredAction(a.Label, a.Probability))),
            LowConfidence = low,
            DecisionProvider = decisions.Name,
            WriterProvider = writer.Name,
            DecisionError = decisionError,
            WriterError = writerError,
            LatencyMs = (int)total.ElapsedMilliseconds,
            DecisionLatencyMs = decision.Ms,
            WriterLatencyMs = draft.Ms,
        };
        db.AiSuggestions.Add(suggestion);
        db.AuditLogs.Add(new AuditLog { ActorId = agentId, Action = "TicketAnalyzed", EntityType = "Ticket", EntityId = ticket.Id.ToString() });
        await db.SaveChangesAsync(ct);

        return ToResponse(suggestion);
    }

    public static AiSuggestionResponse ToResponse(AiSuggestion s)
    {
        var actions = string.IsNullOrEmpty(s.Actions)
            ? []
            : JsonSerializer.Deserialize<List<StoredAction>>(s.Actions) ?? [];
        var (_, recommended) = s.Category is null
            ? (true, (IReadOnlyList<string>)[])
            : TicketDecisionSchema.Evaluate(s.CategoryScore, actions.Select(a => (a.Label, a.Probability)));

        return new AiSuggestionResponse(
            s.Id,
            s.Summary,
            s.DraftReply,
            s.Sentiment is null ? null : Score(s.Sentiment, s.SentimentScore),
            s.Category is null ? null : Score(s.Category, s.CategoryScore),
            actions.Select(a => Score(a.Label, a.Probability)).ToList(),
            recommended,
            s.LowConfidence,
            DecisionAvailable: s.Category is not null,
            WriterAvailable: s.DraftReply is not null,
            DecisionError: s.DecisionError is null ? null : Describe(s.DecisionError),
            WriterError: s.WriterError is null ? null : Describe(s.WriterError),
            s.DecisionProvider,
            s.WriterProvider,
            s.LatencyMs,
            s.CreatedAt,
            s.FinalReply);
    }

    /// <summary>Plain-text context sent to the models. Masked; contains no names, emails, phone numbers or ids.</summary>
    public static string BuildState(Ticket ticket, IReadOnlyList<ApplicationFact> applications, IReadOnlyList<KycFact> kyc)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Ticket subject: {ticket.Subject}");
        sb.AppendLine($"Ticket status: {ticket.Status}");
        var linked = applications.FirstOrDefault(a => a.IsTicketSubject);
        if (linked is not null) sb.AppendLine($"The ticket is about the customer's {linked.Product} application (marked below).");
        sb.AppendLine();
        sb.AppendLine("Customer's applications:");
        if (applications.Count == 0) sb.AppendLine("- none");
        foreach (var a in applications)
        {
            sb.AppendLine($"- {a.Product}: {Words(a.Status)} (opened {a.CreatedAt:yyyy-MM-dd}){(a.IsTicketSubject ? " [this ticket is about it]" : "")}");
            if (a.OfficerReason is { } reason) sb.AppendLine($"  Officer's reason: {reason}");
            if (a.SalarySlip is { } slip) sb.AppendLine($"  Salary slip: {slip}");
        }
        sb.AppendLine();
        sb.AppendLine("Customer's KYC documents:");
        foreach (var type in new[] { "Pan", "Aadhaar", "AddressProof" })
        {
            var doc = kyc.FirstOrDefault(k => k.Type == type);
            var line = doc is null ? "not uploaded" : Words(doc.Status);
            if (doc?.RejectReason is { } why) line += $" (reason: {Clip(why)})";
            sb.AppendLine($"- {Words(type)}: {line}");
        }
        sb.AppendLine();
        sb.AppendLine("Conversation, oldest first:");
        foreach (var m in ticket.Messages.OrderBy(m => m.At).TakeLast(MaxMessages))
        {
            var who = m.AuthorId == ticket.CustomerId ? "Customer" : "Support";
            var body = m.Body.Length > MaxMessageChars ? m.Body[..MaxMessageChars] + " [truncated]" : m.Body;
            sb.AppendLine($"[{who}] {body}");
        }
        // Officer reasons are free text too, so they go through the same masking as the conversation.
        return PiiMasking.MaskFreeText(sb.ToString());
    }

    private static string? Rejected(KycDocumentStatus? status, string? reason) =>
        status == KycDocumentStatus.Rejected && !string.IsNullOrWhiteSpace(reason) ? reason : null;

    private static string Clip(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length > MaxReasonChars ? flat[..MaxReasonChars] + "…" : flat;
    }

    private async Task<Outcome<T>> RunAsync<T>(string part, string provider, Func<CancellationToken, Task<T>> call, TimeSpan timeout, CancellationToken ct)
        where T : class
    {
        var watch = Stopwatch.StartNew();
        string error = "unavailable";
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                var value = await call(cts.Token);
                return new Outcome<T>(value, null, (int)watch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                error = "timeout";
            }
            catch (AiProviderException ex)
            {
                error = ex.Reason;
                if (ex.Permanent) { logger.LogWarning("AI {Part} ({Provider}) unavailable: {Reason}", part, provider, ex.Reason); break; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = "unavailable";
                // Type only: provider messages can echo request content.
                logger.LogWarning("AI {Part} ({Provider}) attempt {Attempt} failed: {Type}", part, provider, attempt, ex.GetType().Name);
                continue;
            }
            logger.LogWarning("AI {Part} ({Provider}) attempt {Attempt} failed: {Reason}", part, provider, attempt, error);
        }
        return new Outcome<T>(null, error, (int)watch.ElapsedMilliseconds);
    }

    private static bool IsValid(TicketDecision d) =>
        TicketDecisionSchema.IsKnown(TicketDecisionSchema.Sentiments, d.Sentiment.Label)
        && TicketDecisionSchema.IsKnown(TicketDecisionSchema.Categories, d.Category.Label)
        && d.Actions.All(a => TicketDecisionSchema.IsKnown(TicketDecisionSchema.Actions, a.Label));

    private static AiScore Score(string label, double? p) => new(label, p, TicketDecisionSchema.IsConfident(p));

    private static string Describe(string reason) => reason switch
    {
        "timeout" => "The model took too long to respond.",
        "not_configured" => "This model is not configured (no API key).",
        "rate_limited" => "The model's rate limit was reached. Try again shortly.",
        "invalid_response" => "The model returned an answer that could not be used.",
        _ => "The model is unavailable right now.",
    };

    private static string Words(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value, "([a-z])([A-Z])", "$1 $2").Replace("Kyc", "KYC");

    private sealed record Outcome<T>(T? Value, string? Error, int Ms) where T : class;
    private sealed record StoredAction(string Label, double? Probability);
}

/// <param name="IsTicketSubject">True for the application the customer linked to the ticket.</param>
/// <param name="OfficerReason">Reason for a Rejected or ActionRequired decision, if any.</param>
/// <param name="SalarySlip">Loans only: readable salary slip status, with the officer's reason when rejected.</param>
public record ApplicationFact(string Product, string Status, DateTime CreatedAt, bool IsTicketSubject = false, string? OfficerReason = null, string? SalarySlip = null);
public record KycFact(string Type, string Status, string? RejectReason = null);
