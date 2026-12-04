using System.Text.Json;
using Bank.Application;
using Bank.Domain;
using Bank.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bank.Tests;

public class PiiFreeTextMaskingTests
{
    [Theory]
    [InlineData("My PAN is ABCDE1234F, please check", "My PAN is XXXXXX234F, please check")]
    [InlineData("pan abcde1234f", "pan XXXXXX234F")]
    [InlineData("Aadhaar 1234 5678 9012 uploaded", "Aadhaar XXXX-XXXX-9012 uploaded")]
    [InlineData("Aadhaar 1234-5678-9012", "Aadhaar XXXX-XXXX-9012")]
    [InlineData("Aadhaar 123456789012", "Aadhaar XXXX-XXXX-9012")]
    [InlineData("mail me at ravi.kumar+test@example.co.in today", "mail me at [email] today")]
    [InlineData("call +91 98765 43210 please", "call [phone] please")]
    [InlineData("call 9876543210", "call [phone]")]
    public void Masks_pii_in_free_text(string input, string expected) =>
        Assert.Equal(expected, PiiMasking.MaskFreeText(input));

    [Theory]
    [InlineData("I applied on 2026-11-20 for ₹5,00,000 over 36 months.")]
    [InlineData("Reference 4E94-2F37, EMI 16251.22")]
    [InlineData("Ticket about my loan, status UnderReview")]
    public void Leaves_ordinary_text_alone(string input) =>
        Assert.Equal(input, PiiMasking.MaskFreeText(input));

    [Fact]
    public void Masking_is_idempotent()
    {
        var once = PiiMasking.MaskFreeText("PAN ABCDE1234F, Aadhaar 1234 5678 9012, a@b.com, 9876543210");
        Assert.Equal(once, PiiMasking.MaskFreeText(once));
    }
}

public class ConfidenceRuleTests
{
    private static readonly (string, double?)[] StrongAction = [("request_document", 0.91), ("close_resolved", 0.1)];

    [Fact]
    public void Confident_category_and_action_recommends_actions_in_order()
    {
        var (low, recommended) = TicketDecisionSchema.Evaluate(0.88, [("request_document", 0.75), ("reverify_kyc", 0.93), ("close_resolved", 0.2)]);
        Assert.False(low);
        Assert.Equal(["reverify_kyc", "request_document"], recommended);
    }

    [Fact]
    public void Category_below_threshold_is_low_confidence_with_no_recommendation()
    {
        var (low, recommended) = TicketDecisionSchema.Evaluate(0.69, StrongAction);
        Assert.True(low);
        Assert.Empty(recommended);
    }

    [Fact]
    public void No_action_above_threshold_is_low_confidence()
    {
        var (low, recommended) = TicketDecisionSchema.Evaluate(0.95, [("request_document", 0.69), ("close_resolved", 0.4)]);
        Assert.True(low);
        Assert.Empty(recommended);
    }

    [Fact]
    public void Exactly_the_threshold_counts_as_confident() =>
        Assert.False(TicketDecisionSchema.Evaluate(0.7, [("close_resolved", 0.7)]).LowConfidence);

    [Fact]
    public void Missing_probability_counts_as_not_confident() =>
        Assert.True(TicketDecisionSchema.Evaluate(null, StrongAction).LowConfidence);
}

public class JevResponseParsingTests
{
    [Fact]
    public void Maps_answers_by_name_and_uses_confidence()
    {
        var json = JsonDocument.Parse("""
            { "model": "typesafe-ai/jev", "answers": [
              { "type": "predicate", "name": "close_resolved", "probability": 0.05 },
              { "type": "choice", "name": "category", "choice": "kyc_issue", "confidence": 0.86,
                "probabilities": [ { "value": "kyc_issue", "probability": 0.86 }, { "value": "documents", "probability": 0.1 } ] },
              { "type": "choice", "name": "sentiment", "choice": "frustrated",
                "probabilities": [ { "value": "frustrated", "probability": 0.64 }, { "value": "angry", "probability": 0.3 } ] },
              { "type": "predicate", "name": "reverify_kyc", "probability": 0.9 },
              { "type": "refusal", "name": "explain_rejection" }
            ] }
            """).RootElement;

        var decision = JevDecisionModel.Parse(json);

        Assert.Equal(new LabelScore("kyc_issue", 0.86), decision.Category);
        Assert.Equal(new LabelScore("frustrated", 0.64), decision.Sentiment); // no confidence: falls back to the chosen option's probability
        Assert.Equal(TicketDecisionSchema.Actions.Count, decision.Actions.Count);
        Assert.Equal(0.9, decision.Actions.Single(a => a.Label == "reverify_kyc").Probability);
        Assert.Null(decision.Actions.Single(a => a.Label == "explain_rejection").Probability); // refusal
        Assert.Null(decision.Actions.Single(a => a.Label == "request_document").Probability); // missing
    }

    [Fact]
    public void Missing_category_is_an_invalid_response()
    {
        var json = JsonDocument.Parse("""{ "answers": [ { "type": "choice", "name": "sentiment", "choice": "neutral", "confidence": 0.9 } ] }""").RootElement;
        var error = Assert.Throws<AiProviderException>(() => JevDecisionModel.Parse(json));
        Assert.Equal("invalid_response", error.Reason);
    }
}

public class JevNativeFormatTests
{
    [Fact]
    public void Maps_native_answers_keyed_by_name()
    {
        var json = JsonDocument.Parse("""
            { "model": "jev-1.13.0", "answers": {
                "sentiment": { "type": "choice", "choice": "frustrated", "confidence": 0.77,
                               "probabilities": { "frustrated": 0.77, "angry": 0.2, "neutral": 0.03, "satisfied": 0.0 } },
                "category":  { "type": "choice", "choice": "kyc_issue",
                               "probabilities": { "kyc_issue": 0.91, "documents": 0.09 } },
                "reverify_kyc":     { "type": "noul", "noul": 0.93 },
                "close_resolved":   { "type": "noul", "noul": 0.02 }
              },
              "usage": { "input_tokens": 512, "output_tokens": 40 } }
            """).RootElement;

        var decision = CloudflareJevDecisionModel.ParseNative(json);

        Assert.Equal(new LabelScore("frustrated", 0.77), decision.Sentiment);
        Assert.Equal(new LabelScore("kyc_issue", 0.91), decision.Category); // no confidence: chosen option's probability
        Assert.Equal(0.93, decision.Actions.Single(a => a.Label == "reverify_kyc").Probability);
        Assert.Null(decision.Actions.Single(a => a.Label == "escalate_to_officer").Probability); // missing answer
    }

    [Fact]
    public void Native_questions_use_only_allowed_keys_and_types()
    {
        var questions = JsonSerializer.SerializeToElement(CloudflareJevDecisionModel.NativeQuestions());
        Assert.Equal(2 + TicketDecisionSchema.Actions.Count, questions.EnumerateObject().Count());
        foreach (var q in questions.EnumerateObject())
        {
            Assert.All(q.Value.EnumerateObject(), p => Assert.Contains(p.Name, new[] { "type", "instructions", "criteria" }));
            Assert.Contains(q.Value.GetProperty("type").GetString(), new[] { "choice", "noul" });
        }
        Assert.Equal(TicketDecisionSchema.Categories.Count, questions.GetProperty("category").GetProperty("criteria").EnumerateObject().Count());
    }
}

public class AnalyzeTicketTests
{
    private sealed class FakeDecisions(Func<int, TicketDecision> answer) : IDecisionModel
    {
        public int Calls;
        public string? LastState;
        public string Name => "fake-decisions";
        public Task<TicketDecision> DecideAsync(string maskedState, CancellationToken ct) { LastState = maskedState; return Task.FromResult(answer(++Calls)); }
    }

    private sealed class FakeWriter(Func<int, TicketDraft> answer) : ILlmClient
    {
        public int Calls;
        public string Name => "fake-writer";
        public Task<TicketDraft> SummarizeAndDraftAsync(string maskedState, CancellationToken ct) => Task.FromResult(answer(++Calls));
    }

    private sealed class NoEmail : IEmailSender
    {
        public Task SendAsync(string to, string subject, string body, CancellationToken ct) => Task.CompletedTask;
    }

    private static readonly Guid Customer = Guid.NewGuid();
    private static readonly Guid Agent = Guid.NewGuid();

    private static readonly TicketDecision Confident = new(
        new LabelScore("frustrated", 0.82),
        new LabelScore("kyc_issue", 0.9),
        TicketDecisionSchema.Actions.Select(a => new LabelScore(a.Label, a.Label == "reverify_kyc" ? 0.88 : 0.1)).ToList());

    private static readonly TicketDraft Draft = new("Customer asks why KYC is pending.", "Thanks for reaching out. Bank Portal Support");

    private static async Task<(AppDbContext Db, Guid TicketId)> ArrangeAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Users.Add(new User { Id = Customer, Email = "priya.sharma@example.com", PasswordHash = "x" });
        db.CustomerProfiles.Add(new CustomerProfile
        {
            UserId = Customer, Name = "Priya Sharma", Dob = new DateOnly(1990, 1, 1), Address = "1 Street",
            Occupation = "Engineer", MonthlyIncome = 50000, PanEncrypted = "x", AadhaarEncrypted = "x",
        });
        var ticket = new Ticket { CustomerId = Customer, Subject = "KYC still pending" };
        ticket.Messages.Add(new TicketMessage
        {
            TicketId = ticket.Id, AuthorId = Customer,
            Body = "I'm Priya, my PAN ABCDE1234F and Aadhaar 1234 5678 9012 were uploaded. Email priya.sharma@example.com, phone 9876543210.",
        });
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();
        return (db, ticket.Id);
    }

    private static AiAssistService Service(AppDbContext db, IDecisionModel d, ILlmClient w) =>
        new(db, d, w, NullLogger<AiAssistService>.Instance);

    [Fact]
    public async Task Pii_is_masked_before_reaching_the_model()
    {
        var (db, id) = await ArrangeAsync();
        var decisions = new FakeDecisions(_ => Confident);
        await Service(db, decisions, new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);

        var state = decisions.LastState!;
        Assert.DoesNotContain("ABCDE1234F", state);
        Assert.DoesNotContain("1234 5678 9012", state);
        Assert.DoesNotContain("priya.sharma@example.com", state);
        Assert.DoesNotContain("9876543210", state);
        Assert.Contains("XXXXXX234F", state);
        Assert.Contains("XXXX-XXXX-9012", state);
    }

    [Fact]
    public async Task Context_includes_linked_application_reasons_and_salary_slip()
    {
        var (db, id) = await ArrangeAsync();
        var loanProduct = new Product { Id = 2, Code = ProductCodes.Loan, Name = "Personal Loan", AnnualInterestRate = 11.5m };
        var savingsProduct = new Product { Id = 1, Code = ProductCodes.Savings, Name = "Savings Account" };
        db.Products.AddRange(loanProduct, savingsProduct);

        var loan = new BankApplication { CustomerId = Customer, ProductId = 2, CreatedAt = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc) };
        loan.ApplyTransition(ApplicationStatus.Submitted, null);
        loan.ApplyTransition(ApplicationStatus.UnderReview, null);
        loan.ApplyTransition(ApplicationStatus.ActionRequired, "Salary slip is blurry, upload a clearer copy");
        var savings = new BankApplication { CustomerId = Customer, ProductId = 1, RejectionCategory = RejectionCategory.Documents, RejectionReason = "Address proof expired" };
        savings.ApplyTransition(ApplicationStatus.Submitted, null);
        savings.ApplyTransition(ApplicationStatus.UnderReview, null);
        savings.ApplyTransition(ApplicationStatus.Rejected, "Address proof expired");
        db.Applications.AddRange(loan, savings);
        db.ApplicationStatusHistory.Add(new ApplicationStatusHistory
        {
            ApplicationId = loan.Id, FromStatus = ApplicationStatus.UnderReview, ToStatus = ApplicationStatus.ActionRequired,
            ChangedBy = Guid.NewGuid(), Reason = "Salary slip is blurry, call 9876543210 if unsure",
        });
        db.KycDocuments.AddRange(
            new KycDocument { CustomerId = Customer, ApplicationId = loan.Id, Type = KycDocumentType.SalarySlip, S3Key = "k1",
                Status = KycDocumentStatus.Rejected, RejectReason = "Image is blurry" },
            new KycDocument { CustomerId = Customer, Type = KycDocumentType.Pan, S3Key = "k2",
                Status = KycDocumentStatus.Rejected, RejectReason = "Name does not match PAN ABCDE1234F" },
            new KycDocument { CustomerId = Customer, Type = KycDocumentType.Aadhaar, S3Key = "k3", Status = KycDocumentStatus.Verified });

        var ticket = await db.Tickets.SingleAsync(t => t.Id == id);
        ticket.ApplicationId = loan.Id;
        await db.SaveChangesAsync();

        var decisions = new FakeDecisions(_ => Confident);
        await Service(db, decisions, new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);
        var state = decisions.LastState!;

        Assert.Contains("The ticket is about the customer's Personal Loan application", state);
        Assert.Contains("- Personal Loan: Action Required (opened 2026-11-20) [this ticket is about it]", state);
        Assert.Contains("Officer's reason: Salary slip is blurry, call [phone] if unsure", state);
        Assert.Contains("Salary slip: Rejected (reason: Image is blurry)", state);
        Assert.Contains("- Savings Account: Rejected", state);
        Assert.Contains("Officer's reason: Documents: Address proof expired", state);
        Assert.Contains("- Pan: Rejected (reason: Name does not match PAN XXXXXX234F)", state);
        Assert.Contains("- Aadhaar: Verified", state);
        Assert.Contains("- Address Proof: not uploaded", state);
        Assert.DoesNotContain("9876543210", state);
        Assert.DoesNotContain("ABCDE1234F", state);
        Assert.DoesNotContain(loan.Id.ToString(), state);
    }

    [Fact]
    public async Task Confident_result_is_saved_with_recommendation()
    {
        var (db, id) = await ArrangeAsync();
        var result = await Service(db, new FakeDecisions(_ => Confident), new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);

        Assert.False(result.LowConfidence);
        Assert.Equal(["reverify_kyc"], result.RecommendedActions);
        Assert.Equal(Draft.DraftReply, result.DraftReply);
        var saved = await db.AiSuggestions.SingleAsync();
        Assert.Equal("kyc_issue", saved.Category);
        Assert.Equal(Draft.Summary, saved.Summary);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "TicketAnalyzed"));
    }

    [Fact]
    public async Task One_failed_model_still_returns_the_other()
    {
        var (db, id) = await ArrangeAsync();
        var result = await Service(db,
            new FakeDecisions(_ => throw new HttpRequestException("boom")),
            new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);

        Assert.False(result.DecisionAvailable);
        Assert.NotNull(result.DecisionError);
        Assert.True(result.WriterAvailable);
        Assert.Equal(Draft.Summary, result.Summary);
        Assert.Empty(result.RecommendedActions);
    }

    [Fact]
    public async Task Transient_failure_is_retried_once()
    {
        var (db, id) = await ArrangeAsync();
        var writer = new FakeWriter(call => call == 1 ? throw new AiProviderException("unavailable") : Draft);
        var result = await Service(db, new FakeDecisions(_ => Confident), writer).AnalyzeAsync(Agent, id, CancellationToken.None);

        Assert.Equal(2, writer.Calls);
        Assert.True(result.WriterAvailable);
    }

    [Fact]
    public async Task Missing_api_key_is_not_retried()
    {
        var (db, id) = await ArrangeAsync();
        var decisions = new FakeDecisions(_ => throw new AiProviderException("not_configured", permanent: true));
        var result = await Service(db, decisions, new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);

        Assert.Equal(1, decisions.Calls);
        Assert.Contains("not configured", result.DecisionError);
    }

    [Fact]
    public async Task Low_category_confidence_returns_no_recommendation()
    {
        var (db, id) = await ArrangeAsync();
        var unsure = Confident with { Category = new LabelScore("documents", 0.55) };
        var result = await Service(db, new FakeDecisions(_ => unsure), new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);

        Assert.True(result.LowConfidence);
        Assert.Empty(result.RecommendedActions);
        Assert.False(result.Category!.Confident);
    }

    [Fact]
    public async Task Unknown_label_is_treated_as_unavailable()
    {
        var (db, id) = await ArrangeAsync();
        var odd = Confident with { Category = new LabelScore("billing", 0.99) };
        var result = await Service(db, new FakeDecisions(_ => odd), new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);

        Assert.False(result.DecisionAvailable);
        Assert.Contains("could not be used", result.DecisionError);
    }

    [Fact]
    public async Task Sent_reply_is_saved_next_to_the_draft()
    {
        var (db, id) = await ArrangeAsync();
        var suggestion = await Service(db, new FakeDecisions(_ => Confident), new FakeWriter(_ => Draft)).AnalyzeAsync(Agent, id, CancellationToken.None);
        var agent = new AgentService(db, new EmailQueue(new NoEmail(), NullLogger<EmailQueue>.Instance));

        await agent.ReplyAsync(Agent, id, "  Edited reply from the agent.  ", suggestion.Id, CancellationToken.None);

        var saved = await db.AiSuggestions.SingleAsync();
        Assert.Equal(Draft.DraftReply, saved.DraftReply);
        Assert.Equal("Edited reply from the agent.", saved.FinalReply);
        Assert.NotNull(saved.RepliedAt);
    }

    [Fact]
    public async Task Suggestion_from_another_ticket_is_rejected()
    {
        var (db, id) = await ArrangeAsync();
        var agent = new AgentService(db, new EmailQueue(new NoEmail(), NullLogger<EmailQueue>.Instance));
        var error = await Assert.ThrowsAsync<AppException>(() => agent.ReplyAsync(Agent, id, "Hi", Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(404, error.StatusCode);
    }
}
