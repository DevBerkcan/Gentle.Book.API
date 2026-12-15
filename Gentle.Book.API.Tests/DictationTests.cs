using System.Net;
using System.Text;
using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Configuration;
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

// Notizen per Sprache diktieren: Beauty + Pro/Agency + switched on by the owner; transcript →
// tidied note or NiSV fields; nothing invented, raw transcript as fallback.
public class DictationTests
{
    [Theory]
    [InlineData(IndustryType.Beauty, SubscriptionPlan.Professional, true)]
    [InlineData(IndustryType.Beauty, SubscriptionPlan.Agency, true)]
    [InlineData(IndustryType.Beauty, SubscriptionPlan.Trial, false)]
    [InlineData(IndustryType.Beauty, SubscriptionPlan.Starter, false)]
    [InlineData(IndustryType.Hairdresser, SubscriptionPlan.Agency, false)]
    public void Gate_BeautyAndPaidProOrAgencyOnly(IndustryType industry, SubscriptionPlan plan, bool allowed) =>
        Assert.Equal(allowed, DictationGate.ValidateAvailability(industry, plan) == null);

    [Theory]
    [InlineData("III", "III")]
    [InlineData("Typ 2", "II")]
    [InlineData("Hauttyp vier", "IV")]
    [InlineData("6", "VI")]
    [InlineData("hell", null)]
    [InlineData("VII", null)]
    public void NormalizeSkinType_OnlyFitzpatrickOneToSix(string input, string? expected) =>
        Assert.Equal(expected, DictationService.NormalizeSkinType(input));

    [Fact]
    public void ParseNisv_TakesOnlyGivenFields()
    {
        var f = DictationService.ParseNisv("{\"bodyArea\":\"Achseln\",\"skinType\":\"Typ 3\",\"parameters\":\"755 nm, 18 J/cm², 3 ms\",\"skinReaction\":null,\"notes\":\"\"}");
        Assert.NotNull(f);
        Assert.Equal("Achseln", f!.BodyArea);
        Assert.Equal("III", f.SkinType);
        Assert.Equal("755 nm, 18 J/cm², 3 ms", f.Parameters);
        Assert.Null(f.SkinReaction);
        Assert.Null(f.Notes);
        Assert.Null(DictationService.ParseNisv("kein json"));
    }

    // ── Service with a fake OpenAI ────────────────────────────────

    private static (DictationService service, List<string> paths, GentleBookDbContext db) BuildService(string chatReply, bool chatFails = false)
    {
        var paths = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            paths.Add(path);
            if (path.EndsWith("audio/transcriptions"))
                return Json(new { text = "Hydrafacial gemacht, Haut leicht gerötet, nächstes Mal ohne Fruchtsäure." });
            if (chatFails) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            return Json(new
            {
                model = "gpt-4o-mini",
                choices = new[] { new { message = new { content = chatReply } } },
                usage = new { prompt_tokens = 80, completion_tokens = 40 },
            });
        });
        var options = new StaticOptionsMonitor<AiProviderOptions>(new AiProviderOptions { ApiKey = "k" });
        var client = new OpenAiClient(new HttpClient(handler) { BaseAddress = new Uri("https://api.openai.test/v1/") }, options);
        var db = TestDbContextFactory.Create();
        return (new DictationService(client, new AiUsageMeter(db), NullLogger<DictationService>.Instance), paths, db);
    }

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Note_TranscribesThenTidies_AndMetersBothCalls()
    {
        var (service, paths, db) = BuildService("- Hydrafacial durchgeführt\n- Haut leicht gerötet\n- nächstes Mal ohne Fruchtsäure");
        var tenantId = Guid.NewGuid();

        var result = await service.ProcessAsync(tenantId, new MemoryStream(new byte[] { 1, 2, 3 }), "diktat.webm", "audio/webm", 20, DictationMode.Note, default);

        Assert.Equal(2, paths.Count);
        Assert.EndsWith("audio/transcriptions", paths[0]);
        Assert.EndsWith("chat/completions", paths[1]);
        Assert.Contains("Fruchtsäure", result.Note);
        Assert.Equal(2, await db.AiUsages.CountAsync(u => u.TenantId == tenantId));
    }

    [Fact]
    public async Task WhenTidyingFails_ReturnsRawTranscript()
    {
        var (service, _, _) = BuildService("", chatFails: true);
        var result = await service.ProcessAsync(Guid.NewGuid(), new MemoryStream(new byte[] { 1 }), "diktat.webm", "audio/webm", 5, DictationMode.Note, default);
        Assert.Equal("Hydrafacial gemacht, Haut leicht gerötet, nächstes Mal ohne Fruchtsäure.", result.Note);
    }

    [Fact]
    public async Task Nisv_FillsFieldsFromDictation()
    {
        var (service, _, _) = BuildService("{\"bodyArea\":\"Achseln\",\"skinType\":\"II\",\"parameters\":\"Diodenlaser 810 nm, 12 J/cm²\",\"skinReaction\":\"leichte Rötung\",\"notes\":null}");
        var result = await service.ProcessAsync(Guid.NewGuid(), new MemoryStream(new byte[] { 1 }), "diktat.webm", "audio/webm", 15, DictationMode.NisvTreatment, default);
        Assert.Equal("Achseln", result.Nisv!.BodyArea);
        Assert.Equal("II", result.Nisv.SkinType);
        Assert.Equal("leichte Rötung", result.Nisv.SkinReaction);
    }

    // ── Controller gates ──────────────────────────────────────────

    private static (DictationController controller, GentleBookDbContext db, Guid tenantId) Controller(
        IndustryType industry, SubscriptionPlan plan, bool switchedOn, string role = "TenantAdmin")
    {
        var dbName = Guid.NewGuid().ToString();
        var db = TestDbContextFactory.Create(dbName);
        var tenant = new Tenant { Name = "Studio", Slug = "s-" + Guid.NewGuid().ToString()[..6], IsActive = true, IndustryType = industry };
        db.Tenants.Add(tenant);
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = "Studio", TimeZone = "Europe/Berlin", AiDictationEnabled = switchedOn });
        db.Subscriptions.Add(new Subscription { TenantId = tenant.Id, Plan = plan, Status = SubscriptionStatus.Active });
        db.SaveChanges();

        var ctx = new TenantContext();
        ctx.Set(tenant.Id, tenant.Slug, isSuperAdmin: false, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", tenant.Id.ToString()),
        }, "TestAuth"));
        var http = new DefaultHttpContext { User = user };
        var audit = new AuditService(db, new HttpContextAccessor { HttpContext = http }, NullLogger<AuditService>.Instance);
        var options = new StaticOptionsMonitor<AiProviderOptions>(new AiProviderOptions { ApiKey = "k" });
        var controller = new DictationController(db, ctx, audit, new AiUsageGate(db), options)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
        return (controller, db, tenant.Id);
    }

    private static IFormFile Audio() => new FormFile(new MemoryStream(new byte[] { 1, 2, 3 }), 0, 3, "audio", "diktat.webm") { Headers = new HeaderDictionary(), ContentType = "audio/webm" };

    [Fact]
    public async Task Transcribe_NonBeautyStudio_Is402()
    {
        var (c, _, _) = Controller(IndustryType.Hairdresser, SubscriptionPlan.Agency, switchedOn: true);
        Assert.Equal(402, ((ObjectResult)await c.Transcribe(Audio(), 5, "note")).StatusCode);
    }

    [Fact]
    public async Task Transcribe_NotSwitchedOn_Is409()
    {
        var (c, _, _) = Controller(IndustryType.Beauty, SubscriptionPlan.Professional, switchedOn: false);
        Assert.IsType<ConflictObjectResult>(await c.Transcribe(Audio(), 5, "note"));
    }

    [Fact]
    public async Task Transcribe_EmployeeIsForbidden()
    {
        var (c, _, _) = Controller(IndustryType.Beauty, SubscriptionPlan.Professional, switchedOn: true, role: "Employee");
        Assert.IsType<ForbidResult>(await c.Transcribe(Audio(), 5, "note"));
    }

    [Fact]
    public async Task Settings_OnlyOwnerCanSwitch_AndOnlyWhenAvailable()
    {
        var (locationAdmin, _, _) = Controller(IndustryType.Beauty, SubscriptionPlan.Professional, false, role: "LocationAdmin");
        Assert.IsType<ForbidResult>(await locationAdmin.UpdateSettings(new DictationController.UpdateDictationSettingsDto(true)));

        var (trial, _, _) = Controller(IndustryType.Beauty, SubscriptionPlan.Trial, false);
        Assert.Equal(402, ((ObjectResult)await trial.UpdateSettings(new DictationController.UpdateDictationSettingsDto(true))).StatusCode);

        var (owner, db, tenantId) = Controller(IndustryType.Beauty, SubscriptionPlan.Professional, false);
        Assert.IsType<OkObjectResult>(await owner.UpdateSettings(new DictationController.UpdateDictationSettingsDto(true)));
        var s = await db.TenantSettings.AsNoTracking().FirstAsync(x => x.TenantId == tenantId);
        Assert.True(s.AiDictationEnabled);
        Assert.NotNull(s.AiDictationEnabledAt);
    }
}
