using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Controllers;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Gentle.Book.API.Tests;

// Gesundheitsfragen vor der Buchung (Beauty).
public class HealthQuestionsTests
{
    private static Service Laser() => new()
    {
        Name = "Laser Achseln", Price = 80m, DurationMinutes = 30, IsActive = true,
        HealthQuestionKeys = new() { "pregnancy", "sunburn" }, HealthQuestionCustom = "Waren Sie in den letzten 4 Wochen beim Waxing?",
    };

    [Fact]
    public void Questions_InCatalogOrder_PlusCustom()
    {
        var q = HealthQuestionRules.QuestionsFor(Laser());
        Assert.Equal(new[] { "pregnancy", "sunburn", "custom" }, q.Select(x => x.Key));
    }

    [Fact]
    public void Validate_AllNo_IsFine_AnyYesOrMissing_IsRejected()
    {
        var s = Laser();
        var allNo = new Dictionary<string, bool> { ["pregnancy"] = false, ["sunburn"] = false, ["custom"] = false };
        Assert.Null(HealthQuestionRules.Validate(s, allNo, "0221 123"));

        var yes = new Dictionary<string, bool>(allNo) { ["sunburn"] = true };
        var msg = HealthQuestionRules.Validate(s, yes, "0221 123");
        Assert.Contains("Rücksprache", msg);
        Assert.Contains("0221 123", msg);

        Assert.Contains("beantworten", HealthQuestionRules.Validate(s, new Dictionary<string, bool> { ["pregnancy"] = false }, null));
        Assert.Contains("beantworten", HealthQuestionRules.Validate(s, null, null));
        Assert.Null(HealthQuestionRules.Validate(new Service { Name = "Massage" }, null, null)); // no questions
    }

    private static (GentleBookDbContext db, Tenant tenant, Service service) Seed(IndustryType industry = IndustryType.Beauty)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, industry, name: "Studio Fragen");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Laser" };
        var service = Laser();
        service.TenantId = tenant.Id;
        service.CategoryId = category.Id;
        db.AddRange(category, service);
        db.SaveChanges();
        return (db, tenant, service);
    }

    [Fact]
    public async Task PublicQuestions_OnlyForBeauty()
    {
        var (db, tenant, service) = Seed();
        var body = ((OkObjectResult)await new HealthQuestionsController(db, new TenantContext()).GetPublic(tenant.Slug)).Value!;
        Assert.Equal(true, body.GetType().GetProperty("enabled")!.GetValue(body));
        Assert.True(((System.Collections.IDictionary)body.GetType().GetProperty("services")!.GetValue(body)!).Contains(service.Id));

        var (hairDb, hair, _) = Seed(IndustryType.Hairdresser);
        var hairBody = ((OkObjectResult)await new HealthQuestionsController(hairDb, new TenantContext()).GetPublic(hair.Slug)).Value!;
        Assert.Equal(false, hairBody.GetType().GetProperty("enabled")!.GetValue(hairBody));
    }

    [Fact]
    public async Task AdminSetting_KeepsOnlyCatalogKeys()
    {
        var (db, tenant, service) = Seed();
        var ctx = new TenantContext();
        ctx.Set(tenant.Id, tenant.Slug, role: "TenantAdmin");
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", "TenantAdmin"),
            new System.Security.Claims.Claim("tenantId", tenant.Id.ToString()),
        }, "TestAuth"));
        var controller = new HealthQuestionsController(db, ctx) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };

        Assert.IsType<OkObjectResult>(await controller.SetService(service.Id, new HealthQuestionsController.SetHealthQuestionsDto(new() { "epilepsy", "made_up" }, "  ")));
        var saved = await db.Services.AsNoTracking().FirstAsync(s => s.Id == service.Id);
        Assert.Equal(new[] { "epilepsy" }, saved.HealthQuestionKeys);
        Assert.Null(saved.HealthQuestionCustom);
    }
}
