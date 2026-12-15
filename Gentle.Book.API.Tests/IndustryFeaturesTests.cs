using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Configuration;
using GentleBook.Api.Controllers;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Options;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Gentle.Book.API.Tests;

// Branchenfunktionen: one central list (IndustryFeatures) drives the gates, the SuperAdmin
// "Branche" tab and the studio's menu.
public class IndustryFeaturesTests
{
    [Fact]
    public void Gates_ReadTheirIndustriesFromTheCentralList()
    {
        foreach (var industry in Enum.GetValues<IndustryType>())
        {
            Assert.Equal(IndustryFeatures.AppliesTo(IndustryFeatures.Nisv, industry), NisvGate.IsIndustryAllowed(industry));
            Assert.Equal(IndustryFeatures.AppliesTo(IndustryFeatures.Dictation, industry), DictationGate.IsIndustryAllowed(industry));
            Assert.Equal(IndustryFeatures.AppliesTo(IndustryFeatures.IntakeForms, industry), IntakeFormIndustryGate.IsAllowed(industry));
        }
        Assert.True(NisvGate.IsIndustryAllowed(IndustryType.Beauty));
        Assert.False(NisvGate.IsIndustryAllowed(IndustryType.Hairdresser));
        Assert.Equal(IndustryFeatures.All.Count, IndustryFeatures.All.Select(f => f.Key).Distinct().Count());
    }

    private static (GentleBookDbContext db, Tenant tenant) Seed(IndustryType industry, SubscriptionPlan plan, bool nisvOn = false)
    {
        var db = TestDbContextFactory.Create();
        var tenant = new Tenant { Name = "Studio", Slug = "s-" + Guid.NewGuid().ToString()[..6], IsActive = true, IndustryType = industry };
        db.Tenants.Add(tenant);
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = "Studio", TimeZone = "Europe/Berlin", NisvEnabled = nisvOn });
        db.Subscriptions.Add(new Subscription { TenantId = tenant.Id, Plan = plan, Status = SubscriptionStatus.Active });
        db.SaveChanges();
        return (db, tenant);
    }

    private static SuperAdminController SuperAdmin(GentleBookDbContext db)
    {
        var httpContext = new DefaultHttpContext { User = ClaimsPrincipalFactory.SuperAdmin(Guid.NewGuid()) };
        var audit = new AuditService(db, new HttpContextAccessor { HttpContext = httpContext }, NullLogger<AuditService>.Instance);
        var emailService = TestServiceFactory.CreateEmailService(db);
        var mollieService = new MollieService(db, new MollieClient(new HttpClient(), new StaticOptionsMonitor<MollieOptions>(new MollieOptions())),
            Options.Create(new MollieOptions()), new FakeBackgroundJobClient(), audit, emailService, NullLogger<MollieService>.Instance);
        return new SuperAdminController(db, TestConfiguration.Build(), emailService, NullLogger<SuperAdminController>.Instance,
            new JwtService(TestConfiguration.Build()), new FakeWebHostEnvironment(), audit, mollieService, new FakeBackgroundJobClient(),
            TestServiceFactory.CreateDataSubjectRequestService(db))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private static object Feature(IActionResult result, string key)
    {
        var body = ((OkObjectResult)result).Value!;
        var features = (System.Collections.IEnumerable)body.GetType().GetProperty("features")!.GetValue(body)!;
        return features.Cast<object>().Single(f => (string)f.GetType().GetProperty("Key")!.GetValue(f)! == key);
    }

    private static object? Prop(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o);

    [Fact]
    public async Task SuperAdmin_ListsFeaturesWithIndustryAndPlanFlags()
    {
        var (db, tenant) = Seed(IndustryType.Beauty, SubscriptionPlan.Trial, nisvOn: true);
        var result = await SuperAdmin(db).GetIndustryFeatures(tenant.Id);

        var nisv = Feature(result, IndustryFeatures.Nisv);
        Assert.Equal(true, Prop(nisv, "appliesToIndustry"));
        Assert.Equal(true, Prop(nisv, "active"));
        var dictation = Feature(result, IndustryFeatures.Dictation);
        Assert.Equal(false, Prop(dictation, "planAllowed")); // AI features: not in Trial
    }

    [Fact]
    public async Task SuperAdmin_CannotSwitchOnFeatureOfOtherIndustryOrPlan()
    {
        var (hair, hairTenant) = Seed(IndustryType.Hairdresser, SubscriptionPlan.Agency);
        Assert.IsType<BadRequestObjectResult>(await SuperAdmin(hair).SetIndustryFeature(hairTenant.Id, IndustryFeatures.Nisv, new SuperAdminController.SetIndustryFeatureDto(true)));

        var (trial, trialTenant) = Seed(IndustryType.Beauty, SubscriptionPlan.Trial);
        Assert.IsType<BadRequestObjectResult>(await SuperAdmin(trial).SetIndustryFeature(trialTenant.Id, IndustryFeatures.Dictation, new SuperAdminController.SetIndustryFeatureDto(true)));

        Assert.IsType<NotFoundObjectResult>(await SuperAdmin(trial).SetIndustryFeature(trialTenant.Id, IndustryFeatures.IntakeForms, new SuperAdminController.SetIndustryFeatureDto(true)));
    }

    [Fact]
    public async Task SuperAdmin_SwitchesFeatureOn_AndLogsIt()
    {
        var (db, tenant) = Seed(IndustryType.Beauty, SubscriptionPlan.Professional);
        Assert.IsType<OkObjectResult>(await SuperAdmin(db).SetIndustryFeature(tenant.Id, IndustryFeatures.Dictation, new SuperAdminController.SetIndustryFeatureDto(true)));

        var s = await db.TenantSettings.AsNoTracking().FirstAsync(x => x.TenantId == tenant.Id);
        Assert.True(s.AiDictationEnabled);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "dictation.enabled"));
    }

    [Fact]
    public async Task ChangingIndustry_KeepsDataButDeactivatesExtras_AndIsAudited()
    {
        var (db, tenant) = Seed(IndustryType.Beauty, SubscriptionPlan.Professional, nisvOn: true);
        var controller = SuperAdmin(db);

        Assert.IsType<NoContentResult>(await controller.UpdateTenant(tenant.Id, new UpdateTenantDto(null, IndustryType.Hairdresser)));

        var nisv = Feature(await controller.GetIndustryFeatures(tenant.Id), IndustryFeatures.Nisv);
        Assert.Equal(false, Prop(nisv, "active"));
        Assert.Equal(true, Prop(nisv, "switchedOn")); // switch (and data) kept
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "tenant.industry_changed"));
    }

    [Fact]
    public async Task StudioEndpoint_OnlyListsExtrasOfItsIndustry()
    {
        var (db, tenant) = Seed(IndustryType.Hairdresser, SubscriptionPlan.Agency);
        var ctx = new TenantContext();
        ctx.Set(tenant.Id, tenant.Slug, isSuperAdmin: false, role: "TenantAdmin");
        var result = await new TenantIndustryFeaturesController(db, ctx).Get();

        var body = ((OkObjectResult)result).Value!;
        var keys = ((System.Collections.IEnumerable)Prop(body, "features")!).Cast<object>().Select(f => (string)Prop(f, "Key")!).ToList();
        Assert.Contains(IndustryFeatures.IntakeForms, keys);
        Assert.DoesNotContain(IndustryFeatures.Nisv, keys);
        Assert.DoesNotContain(IndustryFeatures.Dictation, keys);
    }
}
