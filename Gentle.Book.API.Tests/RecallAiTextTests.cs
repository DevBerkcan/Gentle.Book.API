using System.Net;
using System.Text;
using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Options;
using GentleBook.Api.Services;
using GentleBook.Api.Services.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Gentle.Book.API.Tests;

// Persönliche KI-Erinnerungen: output validation, data minimisation (no name/email/notes to the
// model) and silent fallback to the standard text.
public class RecallAiTextTests
{
    [Fact]
    public void Parse_AcceptsValidJson_AlsoInCodeFence()
    {
        var t = RecallTextGenerator.Parse("```json\n{\"subject\": \"Zeit für frische Haut?\", \"intro\": \"Ihr letztes Hydrafacial ist sechs Wochen her. Regelmäßige Termine halten das Ergebnis frisch.\"}\n```");
        Assert.NotNull(t);
        Assert.Equal("Zeit für frische Haut?", t!.Subject);
    }

    [Theory]
    [InlineData("kein json")]
    [InlineData("{\"subject\": \"\", \"intro\": \"x\"}")]
    [InlineData("{\"subject\": \"Jetzt 20 % Rabatt\", \"intro\": \"Kommen Sie vorbei.\"}")]
    [InlineData("{\"subject\": \"Termin?\", \"intro\": \"Buchen Sie unter https://example.de\"}")]
    [InlineData("{\"subject\": \"Termin?\", \"intro\": \"Hallo [Name], kommen Sie vorbei.\"}")]
    [InlineData("{\"subject\": \"Termin?\", \"intro\": \"Nur 49 € diese Woche.\"}")]
    public void Parse_RejectsUnusableOrInventedOffers(string content) =>
        Assert.Null(RecallTextGenerator.Parse(content));

    [Fact]
    public void Parse_RejectsTooLongText() =>
        Assert.Null(RecallTextGenerator.Parse($"{{\"subject\": \"Termin?\", \"intro\": \"{new string('a', RecallTextGenerator.MaxIntroLength + 1)}\"}}"));

    private sealed record Setup(string DbName, Tenant Tenant, Customer Customer);

    private static Setup Seed()
    {
        var dbName = Guid.NewGuid().ToString();
        using var db = TestDbContextFactory.Create(dbName);
        var tenant = new Tenant { Name = "Studio Glow", Slug = "glow-" + Guid.NewGuid().ToString()[..6], IsActive = true, IndustryType = IndustryType.Beauty };
        db.Tenants.Add(tenant);
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = "Studio Glow", TimeZone = "Europe/Berlin", RecallAiPersonalize = true });
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Gesicht" };
        var service = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Hydrafacial", DurationMinutes = 60, Price = 120m, IsActive = true, RecallIntervalWeeks = 6 };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Annegret", LastName = "Zuckermann", Email = "annegret.z@example.de" };
        db.AddRange(category, service, customer);
        db.Bookings.Add(new Booking
        {
            TenantId = tenant.Id, CustomerId = customer.Id, ServiceId = service.Id, Status = BookingStatus.Completed,
            BookingDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-50)), StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 0),
            AdminNotes = "Rosacea, verträgt kein Fruchtsäurepeeling",
        });
        db.SaveChanges();
        return new Setup(dbName, tenant, customer);
    }

    private static (EmailService email, List<string> requests, GentleBookDbContext db) Build(Setup s, string modelReply)
    {
        var requests = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            requests.Add(req.Content!.ReadAsStringAsync().Result);
            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                model = "gpt-4o-mini",
                choices = new[] { new { message = new { content = modelReply } } },
                usage = new { prompt_tokens = 120, completion_tokens = 60 },
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var options = new StaticOptionsMonitor<AiProviderOptions>(new AiProviderOptions { ApiKey = "test-key", Model = "gpt-4o-mini" });

        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(s.DbName));
        services.AddScoped(_ => new OpenAiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.openai.test/v1/") }, options));
        services.AddScoped<IAiUsageGate, AiUsageGate>();
        services.AddScoped<IAiUsageMeter, AiUsageMeter>();
        services.AddSingleton<IOptionsMonitor<AiProviderOptions>>(options);
        services.AddScoped(sp => new RecallTextGenerator(sp.GetRequiredService<OpenAiClient>(), sp.GetRequiredService<IAiUsageGate>(),
            sp.GetRequiredService<IAiUsageMeter>(), options, NullLogger<RecallTextGenerator>.Instance));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var db = TestDbContextFactory.Create(s.DbName);
        var email = new EmailService(Microsoft.Extensions.Options.Options.Create(new EmailOptions()), Microsoft.Extensions.Options.Options.Create(new InvoiceEmailOptions()),
            db, NullLogger<EmailService>.Instance, scopeFactory, TestConfiguration.Build());
        return (email, requests, db);
    }

    [Fact]
    public async Task Compose_UsesAiText_WithoutSendingPersonalData()
    {
        var s = Seed();
        var (email, requests, db) = Build(s, "{\"subject\": \"Zeit für Ihr nächstes Hydrafacial?\", \"intro\": \"Ihr letztes Hydrafacial liegt sieben Wochen zurück. Mit regelmäßigen Terminen bleibt Ihre Haut frisch und strahlend.\"}");
        var settings = await db.TenantSettings.FirstAsync(x => x.TenantId == s.Tenant.Id);

        var result = await email.ComposeRecallAsync(s.Customer, s.Tenant, settings, useAi: true);

        Assert.True(result.IsAi);
        Assert.Equal("Zeit für Ihr nächstes Hydrafacial?", result.Subject);
        var sent = Assert.Single(requests);
        Assert.Contains("Hydrafacial", sent);
        Assert.DoesNotContain("Annegret", sent);
        Assert.DoesNotContain("Zuckermann", sent);
        Assert.DoesNotContain("annegret.z@example.de", sent);
        Assert.DoesNotContain("Rosacea", sent);
        Assert.Single(await db.AiUsages.Where(u => u.Feature == RecallTextGenerator.Feature).ToListAsync());
    }

    [Fact]
    public async Task Compose_FallsBackToStandardText_WhenAiOutputIsUnusable()
    {
        var s = Seed();
        var (email, _, db) = Build(s, "{\"subject\": \"Nur heute 30 % Rabatt!\", \"intro\": \"Jetzt zuschlagen.\"}");
        var settings = await db.TenantSettings.FirstAsync(x => x.TenantId == s.Tenant.Id);

        var result = await email.ComposeRecallAsync(s.Customer, s.Tenant, settings, useAi: true);

        Assert.False(result.IsAi);
        Assert.Equal("Zeit für Ihren nächsten Termin bei Studio Glow?", result.Subject);
        Assert.Contains("Hydrafacial", result.Intro);
    }

    [Fact]
    public async Task Compose_WithoutAi_DoesNotCallTheModel()
    {
        var s = Seed();
        var (email, requests, db) = Build(s, "{}");
        var settings = await db.TenantSettings.FirstAsync(x => x.TenantId == s.Tenant.Id);

        var result = await email.ComposeRecallAsync(s.Customer, s.Tenant, settings, useAi: false);

        Assert.False(result.IsAi);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData(SubscriptionPlan.Trial, false)]
    [InlineData(SubscriptionPlan.Starter, false)]
    [InlineData(SubscriptionPlan.Professional, true)]
    [InlineData(SubscriptionPlan.Agency, true)]
    public void AiPersonalization_OnlyPaidProAndAgency(SubscriptionPlan plan, bool allowed) =>
        Assert.Equal(allowed, GentleBook.Api.Configuration.RecallGate.IsAiAllowed(plan));
}
