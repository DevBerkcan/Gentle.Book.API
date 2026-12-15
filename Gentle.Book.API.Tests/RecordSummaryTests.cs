using System.Net;
using System.Text;
using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Controllers;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Options;
using GentleBook.Api.Services;
using GentleBook.Api.Services.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gentle.Book.API.Tests;

// "Kurz vor dem Termin": what goes to the model (no personal data), output parsing, gates.
public class RecordSummaryTests
{
    private sealed record Studio(string DbName, Tenant Tenant, Customer Customer, Service Service);

    private static Studio Seed(SubscriptionPlan plan = SubscriptionPlan.Professional, bool enabled = true, bool withNotes = true)
    {
        var dbName = Guid.NewGuid().ToString();
        using var db = TestDbContextFactory.Create(dbName);
        var tenant = new Tenant { Name = "Studio Glow", Slug = "glow-" + Guid.NewGuid().ToString()[..6], IsActive = true, IndustryType = IndustryType.Beauty };
        db.Tenants.Add(tenant);
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = "Studio Glow", TimeZone = "Europe/Berlin", AiRecordSummaryEnabled = enabled });
        db.Subscriptions.Add(new Subscription { TenantId = tenant.Id, Plan = plan, Status = SubscriptionStatus.Active });
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Gesicht" };
        var service = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Hydrafacial", DurationMinutes = 60, Price = 120m, IsActive = true };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Annegret", LastName = "Zuckermann", Email = "annegret.z@example.de", Phone = "+49 171 5550199" };
        db.AddRange(category, service, customer);
        db.Bookings.Add(new Booking
        {
            TenantId = tenant.Id, CustomerId = customer.Id, ServiceId = service.Id, Status = BookingStatus.Completed,
            BookingDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-40)), StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 0),
            AdminNotes = withNotes ? "Verträgt kein Fruchtsäurepeeling, Haut danach stark gerötet" : null,
        });
        db.SaveChanges();
        return new Studio(dbName, tenant, customer, service);
    }

    [Fact]
    public async Task RecordText_ContainsNotesButNoPersonalData()
    {
        var s = Seed();
        using var db = TestDbContextFactory.Create(s.DbName);
        db.NisvTreatmentRecords.Add(new NisvTreatmentRecord
        {
            TenantId = s.Tenant.Id, CustomerId = s.Customer.Id, Technology = NisvTechnology.LaserIpl, CustomerName = "Annegret Zuckermann",
            OperatorName = "Mia", TreatedAt = DateTime.UtcNow.AddDays(-20), BodyArea = "Achseln", SkinType = "II",
            Parameters = "810 nm, 12 J/cm²", SkinReaction = "leichte Rötung", DeleteAfter = new DateOnly(2036, 12, 31),
        });
        db.SaveChanges();

        var text = await RecordSummaryService.BuildRecordTextAsync(db, s.Tenant.Id, s.Customer.Id, DateOnly.FromDateTime(DateTime.UtcNow));

        Assert.NotNull(text);
        Assert.Contains("Fruchtsäurepeeling", text);
        Assert.Contains("810 nm", text);
        Assert.DoesNotContain("Annegret", text);
        Assert.DoesNotContain("Zuckermann", text);
        Assert.DoesNotContain("annegret.z@example.de", text);
        Assert.DoesNotContain("5550199", text);
        Assert.DoesNotContain("Mia", text);
    }

    [Fact]
    public async Task RecordText_NullWhenNothingWritten()
    {
        var s = Seed(withNotes: false);
        using var db = TestDbContextFactory.Create(s.DbName);
        Assert.Null(await RecordSummaryService.BuildRecordTextAsync(db, s.Tenant.Id, s.Customer.Id, DateOnly.FromDateTime(DateTime.UtcNow)));
    }

    [Fact]
    public void Parse_ReadsSummaryAndCapsAttentionPoints()
    {
        var r = RecordSummaryService.Parse("```json\n{\"summary\":\"Kommt alle 6 Wochen zum Hydrafacial.\",\"attention\":[\"a\",\"b\",\"c\",\"d\",\"e\",\"f\"]}\n```");
        Assert.NotNull(r);
        Assert.Equal("Kommt alle 6 Wochen zum Hydrafacial.", r!.Summary);
        Assert.Equal(5, r.Attention.Count);
        Assert.Null(RecordSummaryService.Parse("{\"attention\":[]}"));
        Assert.Null(RecordSummaryService.Parse("kein json"));
    }

    [Fact]
    public async Task Service_SendsRecordToModel_AndMetersUsage()
    {
        string? sentBody = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            sentBody = req.Content!.ReadAsStringAsync().Result;
            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                model = "gpt-4o-mini",
                choices = new[] { new { message = new { content = "{\"summary\":\"Hydrafacial-Stammkundin.\",\"attention\":[\"Kein Fruchtsäurepeeling\"]}" } } },
                usage = new { prompt_tokens = 300, completion_tokens = 60 },
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var options = new StaticOptionsMonitor<AiProviderOptions>(new AiProviderOptions { ApiKey = "k" });
        var db = TestDbContextFactory.Create();
        var service = new RecordSummaryService(new OpenAiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.openai.test/v1/") }, options),
            new AiUsageMeter(db), NullLogger<RecordSummaryService>.Instance);
        var tenantId = Guid.NewGuid();

        var result = await service.SummarizeAsync(tenantId, "- 01.11.2026 Hydrafacial | Notiz Studio: kein Fruchtsäurepeeling", default);

        Assert.Equal("Kein Fruchtsäurepeeling", Assert.Single(result!.Attention));
        Assert.Contains("Fruchts", sentBody);
        Assert.Equal(1, await db.AiUsages.CountAsync(u => u.TenantId == tenantId && u.Feature == RecordSummaryService.Feature));
    }

    // ── Gates ─────────────────────────────────────────────────────

    private static RecordSummaryController Controller(Studio s, string role = "TenantAdmin")
    {
        var db = TestDbContextFactory.Create(s.DbName);
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, isSuperAdmin: false, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
        }, "TestAuth"));
        var http = new DefaultHttpContext { User = user };
        var audit = new AuditService(db, new HttpContextAccessor { HttpContext = http }, NullLogger<AuditService>.Instance);
        return new RecordSummaryController(db, ctx, audit, new AiUsageGate(db), new StaticOptionsMonitor<AiProviderOptions>(new AiProviderOptions { ApiKey = "k" }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    [Fact]
    public async Task Summarize_TrialIs402_SwitchedOffIs409_EmployeeForbidden()
    {
        var trial = Seed(plan: SubscriptionPlan.Trial);
        Assert.Equal(402, ((ObjectResult)await Controller(trial).Summarize(trial.Customer.Id)).StatusCode);

        var off = Seed(enabled: false);
        Assert.IsType<ConflictObjectResult>(await Controller(off).Summarize(off.Customer.Id));

        var pro = Seed();
        Assert.IsType<ForbidResult>(await Controller(pro, role: "Employee").Summarize(pro.Customer.Id));
    }

    [Fact]
    public async Task Summarize_NoNotes_Is422_OtherStudiosCustomer_Is404()
    {
        var empty = Seed(withNotes: false);
        Assert.IsType<UnprocessableEntityObjectResult>(await Controller(empty).Summarize(empty.Customer.Id));

        var a = Seed();
        var b = Seed();
        Assert.IsType<NotFoundObjectResult>(await Controller(a).Summarize(b.Customer.Id));
    }

    [Fact]
    public async Task Settings_OnlyOwnerSwitches()
    {
        var s = Seed(enabled: false);
        Assert.IsType<ForbidResult>(await Controller(s, role: "LocationAdmin").UpdateSettings(new RecordSummaryController.UpdateRecordSummarySettingsDto(true)));
        Assert.IsType<OkObjectResult>(await Controller(s).UpdateSettings(new RecordSummaryController.UpdateRecordSummarySettingsDto(true)));
        using var db = TestDbContextFactory.Create(s.DbName);
        Assert.True((await db.TenantSettings.FirstAsync(x => x.TenantId == s.Tenant.Id)).AiRecordSummaryEnabled);
    }
}
