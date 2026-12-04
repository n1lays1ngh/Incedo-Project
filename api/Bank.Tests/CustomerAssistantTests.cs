using Bank.Application;
using Bank.Domain;
using Bank.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bank.Tests;

public class CustomerAssistantTests
{
    private sealed class FakeChat(Func<int, ChatAnswer> answer) : ICustomerChatModel
    {
        public int Calls;
        public string? Facts;
        public IReadOnlyList<ChatTurn>? Conversation;
        public string Name => "fake-chat";
        public Task<ChatAnswer> ReplyAsync(string maskedFacts, IReadOnlyList<ChatTurn> maskedConversation, CancellationToken ct)
        {
            Facts = maskedFacts;
            Conversation = maskedConversation;
            return Task.FromResult(answer(++Calls));
        }
    }

    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static readonly ChatAnswer Plain = new(
        "Your loan needs a clearer salary slip. Upload it on the application page.",
        ["What should my salary slip look like?", "How long does review take?"], false, "loan");

    private static async Task<(AppDbContext Db, BankApplication Loan)> ArrangeAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Products.AddRange(
            new Product { Id = 1, Code = ProductCodes.Savings, Name = "Savings Account" },
            new Product { Id = 2, Code = ProductCodes.Loan, Name = "Personal Loan", AnnualInterestRate = 11.5m });

        var loan = new BankApplication { CustomerId = Me, ProductId = 2 };
        loan.ApplyTransition(ApplicationStatus.Submitted, null);
        loan.ApplyTransition(ApplicationStatus.UnderReview, null);
        loan.ApplyTransition(ApplicationStatus.ActionRequired, "Salary slip is blurry");
        db.Applications.Add(loan);
        db.ApplicationStatusHistory.Add(new ApplicationStatusHistory
        {
            ApplicationId = loan.Id, FromStatus = ApplicationStatus.UnderReview, ToStatus = ApplicationStatus.ActionRequired,
            ChangedBy = Guid.NewGuid(), Reason = "Salary slip is blurry",
        });
        db.KycDocuments.Add(new KycDocument
        {
            CustomerId = Me, Type = KycDocumentType.Pan, S3Key = "k", Status = KycDocumentStatus.Rejected, RejectReason = "Photo is cut off",
        });

        // Another customer's data must never reach this customer's assistant.
        var others = new BankApplication { CustomerId = Other, ProductId = 1 };
        others.ApplyTransition(ApplicationStatus.Submitted, null);
        others.ApplyTransition(ApplicationStatus.UnderReview, null);
        others.ApplyTransition(ApplicationStatus.Rejected, "Secret other reason");
        others.RejectionReason = "Secret other reason";
        db.Applications.Add(others);

        await db.SaveChangesAsync();
        return (db, loan);
    }

    private static CustomerAssistantService Service(AppDbContext db, ICustomerChatModel model) =>
        new(db, model, NullLogger<CustomerAssistantService>.Instance);

    private static AssistantChatRequest Ask(params (string Role, string Text)[] turns) =>
        new(turns.Select(t => new AssistantTurn(t.Role, t.Text)).ToList());

    [Fact]
    public async Task Facts_are_the_customers_own_and_pii_is_masked_both_ways()
    {
        var (db, _) = await ArrangeAsync();
        var model = new FakeChat(_ => Plain with { Reply = "Your PAN ABCDE1234F was rejected. Call 9876543210." });

        var result = await Service(db, model).ChatAsync(Me,
            Ask(("customer", "My PAN is ABCDE1234F and Aadhaar 1234 5678 9012, why is my loan stuck?")), CancellationToken.None);

        Assert.Contains("Personal Loan: Action Required", model.Facts);
        Assert.Contains("Officer's reason: Salary slip is blurry", model.Facts);
        Assert.Contains("Pan: Rejected (reason: Photo is cut off)", model.Facts);
        Assert.Contains("annual interest rate 11.5%", model.Facts);
        Assert.DoesNotContain("Secret other reason", model.Facts);
        Assert.DoesNotContain("Savings Account: Rejected", model.Facts);

        var sent = model.Conversation!.Single().Text;
        Assert.DoesNotContain("ABCDE1234F", sent);
        Assert.DoesNotContain("1234 5678 9012", sent);
        Assert.Contains("XXXXXX234F", sent);

        // Even if the model repeats an identifier, the customer never sees it unmasked.
        Assert.DoesNotContain("ABCDE1234F", result.Reply);
        Assert.DoesNotContain("9876543210", result.Reply);
        Assert.True(result.Available);
    }

    [Fact]
    public async Task Related_product_links_the_customers_application_and_each_chat_is_audited()
    {
        var (db, loan) = await ArrangeAsync();
        var result = await Service(db, new FakeChat(_ => Plain with { SuggestTicket = true })).ChatAsync(Me, Ask(("customer", "Why is my loan stuck?")), CancellationToken.None);

        Assert.Equal(loan.Id, result.ApplicationId);
        Assert.True(result.SuggestTicket);
        Assert.Equal(2, result.SuggestedQuestions.Count);
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.ActorId == Me && a.Action == CustomerAssistantService.AuditAction));
    }

    [Fact]
    public async Task Model_failure_returns_a_fallback_instead_of_an_error()
    {
        var (db, _) = await ArrangeAsync();
        var model = new FakeChat(_ => throw new AiProviderException("unavailable"));
        var result = await Service(db, model).ChatAsync(Me, Ask(("customer", "Hello?")), CancellationToken.None);

        Assert.False(result.Available);
        Assert.True(result.SuggestTicket);
        Assert.NotEmpty(result.SuggestedQuestions);
        Assert.Equal(2, model.Calls); // one retry
    }

    [Fact]
    public async Task Permanent_failure_is_not_retried()
    {
        var (db, _) = await ArrangeAsync();
        var model = new FakeChat(_ => throw new AiProviderException("not_configured", permanent: true));
        var result = await Service(db, model).ChatAsync(Me, Ask(("customer", "Hello?")), CancellationToken.None);

        Assert.False(result.Available);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task Hourly_limit_returns_429_without_calling_the_model()
    {
        var (db, _) = await ArrangeAsync();
        for (var i = 0; i < CustomerAssistantService.HourlyLimit; i++)
            db.AuditLogs.Add(new AuditLog { ActorId = Me, Action = CustomerAssistantService.AuditAction, EntityType = "Customer", EntityId = Me.ToString() });
        await db.SaveChangesAsync();
        var model = new FakeChat(_ => Plain);

        var ex = await Assert.ThrowsAsync<AppException>(() => Service(db, model).ChatAsync(Me, Ask(("customer", "Hi")), CancellationToken.None));
        Assert.Equal(429, ex.StatusCode);
        Assert.Equal(0, model.Calls);
    }

    [Theory]
    [InlineData("assistant", "customer")]       // must start with the customer
    [InlineData("customer", "assistant")]       // must end with the customer
    [InlineData("customer", "customer")]        // must alternate
    [InlineData("customer", "robot")]           // unknown role
    public async Task Malformed_conversations_are_rejected(string first, string second)
    {
        var (db, _) = await ArrangeAsync();
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            Service(db, new FakeChat(_ => Plain)).ChatAsync(Me, Ask((first, "one"), (second, "two")), CancellationToken.None));
        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public async Task Overlong_message_is_rejected()
    {
        var (db, _) = await ArrangeAsync();
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            Service(db, new FakeChat(_ => Plain)).ChatAsync(Me, Ask(("customer", new string('a', CustomerAssistantService.MaxCustomerChars + 1))), CancellationToken.None));
        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public async Task Start_gives_rule_based_insights_and_questions_without_calling_the_model()
    {
        var (db, _) = await ArrangeAsync();
        var model = new FakeChat(_ => Plain);
        var start = await Service(db, model).StartAsync(Me, CancellationToken.None);

        Assert.Equal(0, model.Calls);
        Assert.Contains(start.Insights, i => i.Contains("PAN card was rejected: Photo is cut off"));
        Assert.Contains(start.Insights, i => i.Contains("Personal Loan application needs action: Salary slip is blurry"));
        Assert.Contains(start.Insights, i => i.Contains("Aadhaar card, address proof"));
        Assert.Contains("Why was my PAN card rejected?", start.SuggestedQuestions);
        Assert.Equal(3, start.SuggestedQuestions.Count);
        Assert.DoesNotContain(start.Insights, i => i.Contains("Secret other reason"));
    }
}
