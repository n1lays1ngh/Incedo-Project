using System.Text;
using Bank.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Bank.Application;

/* ---------- Port (implemented in Infrastructure) ---------- */

/// <summary>Writes the customer assistant's answer. Gets masked text only and cannot take any action.</summary>
public interface ICustomerChatModel
{
    string Name { get; }
    Task<ChatAnswer> ReplyAsync(string maskedFacts, IReadOnlyList<ChatTurn> maskedConversation, CancellationToken ct);
}

public record ChatTurn(bool FromCustomer, string Text);

/// <param name="RelatedProduct">"loan", "savings" or null: which application the conversation is mostly about.</param>
public record ChatAnswer(string Reply, IReadOnlyList<string> SuggestedQuestions, bool SuggestTicket, string? RelatedProduct);

/* ---------- Use case ---------- */

/// <summary>
/// Customer-facing assistant: explains the customer's own application and KYC status, says what to do next,
/// and suggests follow-up questions. It only answers; it cannot submit, change or approve anything.
/// Insights and starter questions are rule-based (no AI call); only chat messages call the model.
/// </summary>
public sealed class CustomerAssistantService(IAppDb db, ICustomerChatModel model, ILogger<CustomerAssistantService> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public const int MaxTurns = 12;
    public const int MaxCustomerChars = 1000;
    public const int MaxReplyChars = 1500;
    public const int HourlyLimit = 30;
    public const string AuditAction = "AssistantChat";

    private const string Greeting =
        "Hi, I'm the Bank Portal assistant. I can explain where your applications stand, which documents you need " +
        "and what to do next. I can't approve, submit or change anything, and for anything I can't answer you can raise a support ticket.";

    private const string Unavailable =
        "Sorry, I can't answer right now. You can try again in a moment, or raise a support ticket and our team will reply.";

    /// <summary>GET /assistant/start: greeting, rule-based insights and starter questions. No AI call.</summary>
    public async Task<AssistantStartResponse> StartAsync(Guid customerId, CancellationToken ct)
    {
        var (applications, kyc) = await CustomerFacts.LoadAsync(db, customerId, null, ct);
        return new AssistantStartResponse(Greeting, Insights(applications, kyc), StarterQuestions(applications, kyc));
    }

    /// <summary>POST /assistant/chat. The conversation lives in the browser; nothing but an audit row is stored.</summary>
    public async Task<AssistantChatResponse> ChatAsync(Guid customerId, AssistantChatRequest request, CancellationToken ct)
    {
        var turns = Validate(request);

        var since = DateTime.UtcNow.AddHours(-1);
        var used = await db.AuditLogs.CountAsync(a => a.ActorId == customerId && a.Action == AuditAction && a.At >= since, ct);
        if (used >= HourlyLimit) throw Errors.TooManyRequests("You've reached the assistant's hourly limit. Please try again later or raise a support ticket.");

        var (applications, kyc) = await CustomerFacts.LoadAsync(db, customerId, null, ct);
        var products = await db.Products.AsNoTracking().OrderBy(p => p.Id).Select(p => new { p.Code, p.Name, p.AnnualInterestRate }).ToListAsync(ct);

        // Everything that leaves the server is masked: account facts and every message in the conversation.
        var facts = PiiMasking.MaskFreeText(BuildFacts(applications, kyc, products.Select(p => (p.Code, p.Name, p.AnnualInterestRate))));
        var masked = turns.Select(t => t with { Text = PiiMasking.MaskFreeText(t.Text) }).ToList();

        db.AuditLogs.Add(new AuditLog { ActorId = customerId, Action = AuditAction, EntityType = "Customer", EntityId = customerId.ToString() });
        await db.SaveChangesAsync(ct);

        var answer = await AskAsync(facts, masked, ct);
        if (answer is null)
            return new AssistantChatResponse(Unavailable, StarterQuestions(applications, kyc), SuggestTicket: true, ApplicationId: null, Available: false);

        var reply = PiiMasking.MaskFreeText(answer.Reply.Trim());
        if (reply.Length > MaxReplyChars) reply = reply[..MaxReplyChars].TrimEnd() + "…";
        var questions = answer.SuggestedQuestions
            .Select(q => PiiMasking.MaskFreeText(q.Trim()))
            .Where(q => q.Length is > 0 and <= 140)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();
        var code = answer.RelatedProduct?.Trim().ToLowerInvariant() switch
        {
            "loan" => ProductCodes.Loan,
            "savings" => ProductCodes.Savings,
            _ => null,
        };
        var related = code is null ? null : applications.FirstOrDefault(a => a.Code == code)?.Id;

        return new AssistantChatResponse(reply, questions, answer.SuggestTicket, related, Available: true);
    }

    private static List<ChatTurn> Validate(AssistantChatRequest request)
    {
        var messages = request.Messages ?? [];
        if (messages.Count is 0 or > MaxTurns) throw Errors.BadRequest($"Send between 1 and {MaxTurns} messages.");

        var turns = new List<ChatTurn>();
        foreach (var m in messages)
        {
            var fromCustomer = m.Role?.Trim().ToLowerInvariant() switch
            {
                "customer" => true,
                "assistant" => false,
                _ => throw Errors.BadRequest("Each message's role must be \"customer\" or \"assistant\"."),
            };
            var text = (m.Text ?? "").Trim();
            if (text.Length == 0) throw Errors.BadRequest("Messages cannot be empty.");
            if (fromCustomer && text.Length > MaxCustomerChars) throw Errors.BadRequest($"Keep each message under {MaxCustomerChars} characters.");
            if (turns.Count > 0 && turns[^1].FromCustomer == fromCustomer) throw Errors.BadRequest("Messages must alternate between customer and assistant.");
            turns.Add(new ChatTurn(fromCustomer, text));
        }
        if (!turns[0].FromCustomer || !turns[^1].FromCustomer) throw Errors.BadRequest("The conversation must start and end with a customer message.");
        return turns;
    }

    private async Task<ChatAnswer?> AskAsync(string facts, IReadOnlyList<ChatTurn> turns, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            try
            {
                var answer = await model.ReplyAsync(facts, turns, cts.Token);
                if (!string.IsNullOrWhiteSpace(answer.Reply)) return answer;
                logger.LogWarning("Customer assistant ({Provider}) returned an empty reply", model.Name);
            }
            catch (AiProviderException ex)
            {
                // Reason only: provider messages can echo request content.
                logger.LogWarning("Customer assistant ({Provider}) attempt {Attempt} failed: {Reason}", model.Name, attempt, ex.Reason);
                if (ex.Permanent) return null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Customer assistant ({Provider}) attempt {Attempt} timed out", model.Name, attempt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Customer assistant ({Provider}) attempt {Attempt} failed: {Type}", model.Name, attempt, ex.GetType().Name);
            }
        }
        return null;
    }

    /// <summary>Facts the model may use: how the portal works, the two products, and this customer's own status. No names or ids.</summary>
    public static string BuildFacts(IReadOnlyList<ApplicationFact> applications, IReadOnlyList<KycFact> kyc,
        IEnumerable<(string Code, string Name, decimal? Rate)> products)
    {
        var sb = new StringBuilder();
        sb.AppendLine("How Bank Portal works:");
        foreach (var p in products)
            sb.AppendLine(p.Rate is { } rate
                ? $"- Product: {p.Name}, annual interest rate {rate:0.##}%."
                : $"- Product: {p.Name}.");
        sb.AppendLine("- KYC needs three documents: PAN card, Aadhaar card and address proof. They are uploaded once on the KYC page and reused for every application. Files must be PDF, JPG or PNG and at most 5 MB.");
        sb.AppendLine("- A loan application also needs a salary slip, uploaded on that loan application's page. A loan cannot be submitted without one or approved until it is verified.");
        sb.AppendLine("- Statuses: Draft (not submitted yet), Submitted, KYC Pending (waiting for the customer's KYC documents to be verified), KYC Verified, Under Review (a bank officer is reviewing it), Approved, Rejected, Action Required (the officer asked for a fix; update the application and submit it again).");
        sb.AppendLine("- If a KYC document is rejected, the customer uploads a new copy on the KYC page and it goes back for review.");
        sb.AppendLine("- The loan EMI is calculated by the bank on the Apply page (EMI preview). If the EMI is more than 50% of monthly income the app shows a warning, but an officer makes the decision.");
        sb.AppendLine("- Bank officers make every decision. The customer gets a notification and an email when a status changes. There is no fixed review time.");
        sb.AppendLine("- Pages: Dashboard, Profile, KYC documents, Apply, each application's page, and Help (support tickets, answered by the support team).");
        sb.AppendLine();
        CustomerFacts.AppendAccount(sb, applications, kyc, "");
        return sb.ToString();
    }

    /// <summary>Plain next steps from the customer's status. Rule-based, so always correct and free.</summary>
    public static IReadOnlyList<string> Insights(IReadOnlyList<ApplicationFact> applications, IReadOnlyList<KycFact> kyc)
    {
        var tips = new List<string>();
        foreach (var doc in kyc.Where(k => k.Status == nameof(KycDocumentStatus.Rejected)))
            tips.Add($"Your {DocName(doc.Type)} was rejected{(doc.RejectReason is { } r ? $": {r}" : "")}. Upload a new copy on the KYC page.");

        var missing = new[] { "Pan", "Aadhaar", "AddressProof" }.Where(t => kyc.All(k => k.Type != t)).Select(DocName).ToList();
        if (missing.Count > 0) tips.Add($"Upload your {string.Join(", ", missing)} on the KYC page to complete KYC.");

        foreach (var a in applications)
        {
            switch (a.Status)
            {
                case nameof(ApplicationStatus.ActionRequired):
                    tips.Add($"Your {a.Product} application needs action{(a.OfficerReason is { } r ? $": {r}" : "")}. Fix it on the application page and submit it again.");
                    break;
                case nameof(ApplicationStatus.Draft):
                    tips.Add($"Your {a.Product} application is still a draft. Submit it when it's ready.");
                    break;
                case nameof(ApplicationStatus.KycPending):
                    tips.Add($"Your {a.Product} application is waiting for your KYC documents to be verified.");
                    break;
                case nameof(ApplicationStatus.UnderReview):
                    tips.Add($"Your {a.Product} application is with a bank officer for review. You'll be notified when it's decided.");
                    break;
            }
            if (a.SalarySlip is { } slip && slip.StartsWith("Rejected", StringComparison.Ordinal))
                tips.Add($"The salary slip on your {a.Product} application was rejected. Upload a clearer copy on the application page.");
        }

        if (applications.Count == 0) tips.Add("You have no applications yet. You can apply for a savings account or a personal loan on the Apply page.");
        return tips.Take(4).ToList();
    }

    /// <summary>Questions the customer is likely to ask next, based on their status. Rule-based.</summary>
    public static IReadOnlyList<string> StarterQuestions(IReadOnlyList<ApplicationFact> applications, IReadOnlyList<KycFact> kyc)
    {
        var questions = new List<string>();
        foreach (var doc in kyc.Where(k => k.Status == nameof(KycDocumentStatus.Rejected)))
            questions.Add($"Why was my {DocName(doc.Type)} rejected?");
        foreach (var a in applications)
        {
            if (a.Status == nameof(ApplicationStatus.ActionRequired)) questions.Add($"What do I need to fix on my {a.Product} application?");
            if (a.Status == nameof(ApplicationStatus.Rejected)) questions.Add($"Why was my {a.Product} application rejected?");
            if (a.Status == nameof(ApplicationStatus.KycPending)) questions.Add("Why is my application waiting for KYC?");
            if (a.Status == nameof(ApplicationStatus.UnderReview)) questions.Add($"What happens while my {a.Product} application is under review?");
            if (a.SalarySlip is { } slip && !slip.StartsWith("Verified", StringComparison.Ordinal)) questions.Add("What should my salary slip look like?");
        }
        if (applications.Count == 0) questions.Add("Which account should I apply for?");
        questions.AddRange(["What documents do I need for a loan?", "How is my loan EMI calculated?", "How do I contact the support team?"]);
        return questions.Distinct().Take(3).ToList();
    }

    private static string DocName(string type) => type switch
    {
        "Pan" => "PAN card",
        "Aadhaar" => "Aadhaar card",
        "AddressProof" => "address proof",
        _ => CustomerFacts.Words(type).ToLowerInvariant(),
    };
}
