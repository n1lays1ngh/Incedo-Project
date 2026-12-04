namespace Bank.Domain;

/// <summary>The fixed decision schema for the support assistant. Labels are what the models must answer with.</summary>
public static class TicketDecisionSchema
{
    /// <summary>Below this probability an answer is shown as low confidence instead of as a recommendation.</summary>
    public const double ConfidenceThreshold = 0.7;

    public static readonly IReadOnlyList<(string Label, string Description)> Sentiments =
    [
        ("angry", "Hostile or furious; uses strong language or threatens to leave or complain."),
        ("frustrated", "Annoyed or worried about delays, repeated effort or unclear status, but not hostile."),
        ("neutral", "Matter-of-fact question or request with no strong emotion."),
        ("satisfied", "Happy, thankful or confirming that an issue is resolved."),
    ];

    public static readonly IReadOnlyList<(string Label, string Description)> Categories =
    [
        ("kyc_issue", "Identity verification: PAN, Aadhaar or address proof uploads, rejections or verification status."),
        ("loan_status", "Progress, decision or terms of a personal loan application, including EMI and eligibility."),
        ("account_opening", "Opening a savings account: account type, nominee, consent or approval."),
        ("documents", "Application documents other than KYC, such as a salary slip, or problems uploading files."),
        ("general_query", "Anything else: how the portal works, login, profile changes or general questions."),
    ];

    public static readonly IReadOnlyList<(string Label, string Description)> Actions =
    [
        ("request_document", "Ask the customer to upload or re-upload a specific document."),
        ("reverify_kyc", "Ask an officer to re-check the customer's KYC documents."),
        ("escalate_to_officer", "Hand the case to the credit officer handling the application."),
        ("explain_rejection", "Explain why an application or document was rejected and what the customer can do next."),
        ("share_loan_eligibility", "Explain loan eligibility, EMI or the EMI-to-income guideline."),
        ("close_resolved", "The customer's issue is resolved and the ticket can be closed."),
    ];

    public static bool IsConfident(double? probability) => probability >= ConfidenceThreshold;

    /// <summary>
    /// The confidence rule. The assistant only recommends next actions when it is confident about what the ticket is
    /// about (category ≥ 0.7) and at least one action is ≥ 0.7. Otherwise it returns LowConfidence and no recommendation,
    /// and the agent decides without a suggestion. A missing probability counts as not confident.
    /// </summary>
    public static (bool LowConfidence, IReadOnlyList<string> Recommended) Evaluate(
        double? categoryProbability, IEnumerable<(string Label, double? Probability)> actions)
    {
        var confident = actions
            .Where(a => IsConfident(a.Probability))
            .OrderByDescending(a => a.Probability)
            .Select(a => a.Label)
            .ToList();
        var low = !IsConfident(categoryProbability) || confident.Count == 0;
        return (low, low ? [] : confident);
    }

    public static bool IsKnown(IReadOnlyList<(string Label, string Description)> labels, string? value) =>
        value is not null && labels.Any(l => l.Label == value);
}

/// <summary>One AI analysis of a ticket, and the reply the agent actually sent after editing the draft.</summary>
public class AiSuggestion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TicketId { get; set; }
    public Guid AgentId { get; set; }

    public string? Summary { get; set; }
    public string? DraftReply { get; set; }
    public string? Sentiment { get; set; }
    public double? SentimentScore { get; set; }
    public string? Category { get; set; }
    public double? CategoryScore { get; set; }
    /// <summary>JSON array of {"label","probability"} for every next-best action.</summary>
    public string? Actions { get; set; }
    public bool LowConfidence { get; set; }

    public string? DecisionProvider { get; set; }
    public string? WriterProvider { get; set; }
    /// <summary>Short reason a section is missing (e.g. "timeout"); never provider response bodies.</summary>
    public string? DecisionError { get; set; }
    public string? WriterError { get; set; }
    public int LatencyMs { get; set; }
    public int? DecisionLatencyMs { get; set; }
    public int? WriterLatencyMs { get; set; }

    public string? FinalReply { get; set; }
    public DateTime? RepliedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
