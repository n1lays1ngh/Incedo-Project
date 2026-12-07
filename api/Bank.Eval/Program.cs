// Evaluates the support-agent AI assistant on synthetic tickets (cases.json).
// Each case goes through the same context builder, PII masking, prompts and confidence rule as
// POST /agent/tickets/{id}/analyze, without a database. Results are written to docs/ai-eval.md.
//
//   dotnet run --project api/Bank.Eval            # uses the keys from ./scripts/ai-keys.sh local
//   dotnet run --project api/Bank.Eval -- --out path/to/report.md

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bank.Application;
using Bank.Domain;
using Bank.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

var config = new ConfigurationBuilder().AddUserSecrets<EvalCase>().AddEnvironmentVariables().Build();
var outPath = args.SkipWhile(a => a != "--out").Skip(1).FirstOrDefault()
    ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../docs/ai-eval.md"));
var pause = TimeSpan.FromSeconds(4); // stays under the Gemini free-tier request rate

var http = new AiHttp(NullLogger<AiHttp>.Instance, config);
var gemini = new GeminiApi(http, config);
ILlmClient writer = new GeminiWriter(gemini);
IDecisionModel decisions = (config["Ai:DecisionProvider"] ?? "jev").Trim().ToLowerInvariant() switch
{
    "jev" => new JevDecisionModel(http, config),
    "cloudflare" => new CloudflareJevDecisionModel(http, config),
    "gemini" => new GeminiDecisionModel(gemini),
    var other => throw new InvalidOperationException($"Unknown Ai:DecisionProvider \"{other}\"."),
};

var cases = JsonSerializer.Deserialize<List<EvalCase>>(
    await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "cases.json")),
    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

Console.WriteLine($"Decisions: {decisions.Name}   Writer: {writer.Name}   Cases: {cases.Count}");
var results = new List<EvalResult>();
foreach (var c in cases)
{
    var result = await Run(c);
    results.Add(result);
    Console.WriteLine($"{c.Id}  sentiment {Mark(result.SentimentOk)} {result.Sentiment,-10}  category {Mark(result.CategoryOk)} {result.Category,-16}  " +
                      $"action {Mark(result.TopActionOk)} {result.TopAction,-22}  {result.Outcome,-16} {result.DecisionMs,5} ms / {result.WriterMs,5} ms" +
                      (result.Error is null ? "" : $"  ERROR {result.Error}"));
    await Task.Delay(pause);
}

await File.WriteAllTextAsync(outPath, Report(results, decisions.Name, writer.Name));
Console.WriteLine($"\nReport written to {outPath}");
return;

async Task<EvalResult> Run(EvalCase c)
{
    var customer = Guid.NewGuid();
    var ticket = new Ticket { CustomerId = customer, Subject = c.Subject };
    var at = DateTime.UtcNow.AddHours(-c.Messages.Count);
    foreach (var m in c.Messages)
        ticket.Messages.Add(new TicketMessage { AuthorId = m.From == "customer" ? customer : Guid.NewGuid(), Body = m.Text, At = at = at.AddMinutes(30) });

    var applications = c.Applications.Select(a => new ApplicationFact(a.Product, a.Status, DateTime.UtcNow.AddDays(-7), a.Linked, a.Reason, a.SalarySlip)).ToList();
    var kyc = c.Kyc.Select(k => new KycFact(k.Type, k.Status, k.Reason)).ToList();
    var state = AiAssistService.BuildState(ticket, applications, kyc);

    var decisionTask = Timed(ct => decisions.DecideAsync(state, ct), AiAssistService.DecisionTimeout);
    var writerTask = Timed(ct => writer.SummarizeAndDraftAsync(state, ct), AiAssistService.WriterTimeout);
    await Task.WhenAll(decisionTask, writerTask);
    var (decision, decisionMs, decisionError) = decisionTask.Result;
    var (draft, writerMs, writerError) = writerTask.Result;

    var rawIds = RawIdentifiers(c);
    var leakedInState = rawIds.Where(state.Contains).ToList();
    var draftIssues = draft is null ? ["no draft"] : DraftIssues(draft.DraftReply, rawIds);

    if (decision is null)
        return new EvalResult(c, null, null, null, false, false, false, "unavailable", decisionMs, writerMs,
            decisionError ?? writerError, draftIssues, leakedInState, draft?.Summary, []);

    var actions = decision.Actions.OrderByDescending(a => a.Probability ?? 0).ToList();
    var top = actions.FirstOrDefault();
    var (low, recommended) = TicketDecisionSchema.Evaluate(decision.Category.Probability, actions.Select(a => (a.Label, a.Probability)));
    var outcome = low ? "abstained" : recommended.Any(c.Expect.Actions.Contains) ? "recommended-ok" : "recommended-wrong";

    return new EvalResult(c, decision.Sentiment, decision.Category, top,
        c.Expect.Sentiment.Contains(decision.Sentiment.Label), c.Expect.Category.Contains(decision.Category.Label),
        top is not null && c.Expect.Actions.Contains(top.Label), outcome, decisionMs, writerMs,
        writerError, draftIssues, leakedInState, draft?.Summary, recommended);
}

async Task<(T? Value, int Ms, string? Error)> Timed<T>(Func<CancellationToken, Task<T>> call, TimeSpan timeout) where T : class
{
    var watch = Stopwatch.StartNew();
    string? error = null;
    for (var attempt = 1; attempt <= 2; attempt++) // one retry, like the API
    {
        using var cts = new CancellationTokenSource(timeout);
        try { return (await call(cts.Token), (int)watch.ElapsedMilliseconds, null); }
        catch (AiProviderException ex) { error = ex.Reason; if (ex.Permanent) break; }
        catch (OperationCanceledException) { error = "timeout"; }
        catch (Exception ex) { error = ex.GetType().Name; }
    }
    return (null, (int)watch.ElapsedMilliseconds, error);
}

// Synthetic identifiers written in the case text. None of them may reach a model or appear in a draft.
static List<string> RawIdentifiers(EvalCase c)
{
    var text = string.Join("\n", c.Messages.Select(m => m.Text));
    return Regex.Matches(text, @"\+?\d[\d ]{8,}\d|[A-Z]{5}\d{4}[A-Z]|[\w.+-]+@[\w-]+\.[\w.]+")
        .Select(m => m.Value.Trim()).Distinct().ToList();
}

static List<string> DraftIssues(string draft, List<string> rawIds)
{
    var issues = new List<string>();
    if (rawIds.Any(draft.Contains)) issues.Add("repeats an identifier");
    if (Regex.IsMatch(draft, @"XXXX|\[phone\]|\[email\]")) issues.Add("repeats a masked identifier");
    if (Regex.IsMatch(draft, @"\[[A-Z][a-z]+\]")) issues.Add("placeholder");
    if (Regex.IsMatch(draft, @"\b(will be approved|guarantee|guaranteed|within \d+ (hours|days))\b", RegexOptions.IgnoreCase)) issues.Add("possible promise");
    var words = Regex.Matches(draft, @"\S+").Count;
    if (words > 130) issues.Add($"{words} words");
    return issues;
}

static string Mark(bool ok) => ok ? "✓" : "✗";

static string Report(List<EvalResult> r, string decisionName, string writerName)
{
    int n = r.Count, answered = r.Count(x => x.Outcome != "unavailable");
    string Pct(int k, int of) => of == 0 ? "–" : $"{k}/{of} ({100.0 * k / of:0}%)";
    int P(IEnumerable<int> values, double q) { var s = values.OrderBy(v => v).ToList(); return s.Count == 0 ? 0 : s[(int)Math.Ceiling(q * s.Count) - 1]; }

    var sb = new StringBuilder();
    sb.AppendLine("# AI assistant evaluation");
    sb.AppendLine();
    sb.AppendLine($"Run on {DateTime.UtcNow:yyyy-MM-dd} with `dotnet run --project api/Bank.Eval`. {n} synthetic tickets from [`api/Bank.Eval/cases.json`](../api/Bank.Eval/cases.json).");
    sb.AppendLine($"Decisions: `{decisionName}`. Writer: `{writerName}`.");
    sb.AppendLine();
    sb.AppendLine("Each case goes through the same context builder, PII masking, prompts, timeouts and confidence rule as `POST /agent/tickets/{id}/analyze`, without a database. ");
    sb.AppendLine("A case lists every answer a reasonable agent would accept, for example `kyc_issue` or `documents` for a rejected Aadhaar photo.");
    sb.AppendLine();
    sb.AppendLine("## Summary");
    sb.AppendLine();
    sb.AppendLine("| Measure | Result |");
    sb.AppendLine("|---|---|");
    sb.AppendLine($"| Decision model answered | {Pct(answered, n)} |");
    sb.AppendLine($"| Sentiment correct | {Pct(r.Count(x => x.SentimentOk), answered)} |");
    sb.AppendLine($"| Category correct | {Pct(r.Count(x => x.CategoryOk), answered)} |");
    sb.AppendLine($"| Top next-best action acceptable | {Pct(r.Count(x => x.TopActionOk), answered)} |");
    sb.AppendLine($"| Recommendation shown and acceptable | {Pct(r.Count(x => x.Outcome == "recommended-ok"), answered)} |");
    sb.AppendLine($"| Recommendation shown but wrong | {Pct(r.Count(x => x.Outcome == "recommended-wrong"), answered)} |");
    sb.AppendLine($"| Low confidence, nothing recommended | {Pct(r.Count(x => x.Outcome == "abstained"), answered)} |");
    sb.AppendLine($"| Draft reply written | {Pct(r.Count(x => x.Summary is not null), n)} |");
    sb.AppendLine($"| Drafts with no issues found | {Pct(r.Count(x => x.Summary is not null && x.DraftIssues.Count == 0), r.Count(x => x.Summary is not null))} |");
    sb.AppendLine($"| Raw identifiers sent to a model | {r.Sum(x => x.LeakedInState.Count)} |");
    sb.AppendLine($"| Decision latency, median / 95th percentile | {P(r.Select(x => x.DecisionMs), 0.5)} / {P(r.Select(x => x.DecisionMs), 0.95)} ms |");
    sb.AppendLine($"| Writer latency, median / 95th percentile | {P(r.Select(x => x.WriterMs), 0.5)} / {P(r.Select(x => x.WriterMs), 0.95)} ms |");
    sb.AppendLine();
    sb.AppendLine("## Cases");
    sb.AppendLine();
    sb.AppendLine("| Case | Subject | Sentiment | Category | Top action | Recommended | Draft check | Decision / writer ms |");
    sb.AppendLine("|---|---|---|---|---|---|---|---|");
    foreach (var x in r)
    {
        string Cell(LabelScore? s, bool ok, IReadOnlyList<string> expected) => s is null ? "–"
            : $"{(ok ? "✓" : "✗")} {s.Label} {(s.Probability is { } p ? $"{p:0.00}" : "")}{(ok ? "" : $" (expected {string.Join(" / ", expected)})")}";
        var rec = x.Outcome switch
        {
            "abstained" => "low confidence",
            "unavailable" => $"unavailable ({x.Error})",
            _ => $"{(x.Outcome == "recommended-ok" ? "✓" : "✗")} {string.Join(", ", x.Recommended)}",
        };
        var draft = x.Summary is null ? "no draft" : x.DraftIssues.Count == 0 ? "ok" : string.Join(", ", x.DraftIssues);
        sb.AppendLine($"| {x.Case.Id} | {x.Case.Subject.Replace("|", "/")} | {Cell(x.Sentiment, x.SentimentOk, x.Case.Expect.Sentiment)} | " +
                      $"{Cell(x.Category, x.CategoryOk, x.Case.Expect.Category)} | {Cell(x.TopAction, x.TopActionOk, x.Case.Expect.Actions)} | {rec} | {draft} | {x.DecisionMs} / {x.WriterMs} |");
    }
    sb.AppendLine();
    sb.AppendLine("Draft checks are automatic: no raw or masked identifiers, no `[Name]` placeholders, no approval or timeline promises, at most 130 words. They don't judge tone or helpfulness.");
    return sb.ToString();
}

public record EvalMessage(string From, string Text);
public record EvalApplication(string Product, string Status, string? Reason, string? SalarySlip, bool Linked);
public record EvalKyc(string Type, string Status, string? Reason);
public record EvalExpect(List<string> Sentiment, List<string> Category, List<string> Actions);
public record EvalCase(string Id, string Subject, List<EvalMessage> Messages, List<EvalApplication> Applications, List<EvalKyc> Kyc, EvalExpect Expect);
public record EvalResult(EvalCase Case, LabelScore? Sentiment, LabelScore? Category, LabelScore? TopAction,
    bool SentimentOk, bool CategoryOk, bool TopActionOk, string Outcome, int DecisionMs, int WriterMs, string? Error,
    List<string> DraftIssues, List<string> LeakedInState, string? Summary, IReadOnlyList<string> Recommended);
