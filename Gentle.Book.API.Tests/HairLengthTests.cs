using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Controllers;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.DTOs;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gentle.Book.API.Tests;

// Preis & Dauer nach Haarlänge (Friseur): resolution with fallbacks, booking validation,
// availability using the long-hair duration, the public options and the admin settings.
public class HairLengthTests
{
    private static Service Cut(bool enabled = true) => new()
    {
        Name = "Waschen, Schneiden, Föhnen", Price = 45m, DurationMinutes = 45, IsActive = true,
        HairLengthPricing = enabled, PriceMedium = 55m, DurationMedium = 60, PriceLong = 69m, DurationLong = 75,
    };

    [Fact]
    public void Resolve_PicksLengthValues_WithFallbacks()
    {
        var s = Cut();
        Assert.Equal((45, 45m), HairLengthRules.Resolve(s, "Short"));
        Assert.Equal((60, 55m), HairLengthRules.Resolve(s, "medium"));
        Assert.Equal((75, 69m), HairLengthRules.Resolve(s, "Long"));
        Assert.Equal((45, 45m), HairLengthRules.Resolve(s, null));

        var onlyLongPrice = new Service { Price = 40m, DurationMinutes = 30, HairLengthPricing = true, PriceLong = 60m };
        Assert.Equal((30, 60m), HairLengthRules.Resolve(onlyLongPrice, "Long"));     // duration falls back
        Assert.Equal((30, 40m), HairLengthRules.Resolve(onlyLongPrice, "Medium"));   // nothing set → normal

        Assert.Equal((45, 45m), HairLengthRules.Resolve(Cut(enabled: false), "Long")); // switched off → normal
    }

    private static (GentleBookDbContext db, Tenant tenant, Service service) Seed(IndustryType industry = IndustryType.Hairdresser)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, industry, name: "Salon Laenge");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Schnitt" };
        var service = Cut();
        service.TenantId = tenant.Id;
        service.CategoryId = category.Id;
        db.AddRange(category, service);
        db.SaveChanges();
        return (db, tenant, service);
    }

    [Fact]
    public async Task ForBooking_RequiresLengthForHairdresser_IgnoresItElsewhere()
    {
        var (db, tenant, service) = Seed();
        Assert.Equal("Bitte die Haarlänge auswählen.", (await HairLengthRules.ForBookingAsync(db, tenant.Id, service, null)).Error);
        Assert.Equal("Long", (await HairLengthRules.ForBookingAsync(db, tenant.Id, service, "long")).Length);

        var (beautyDb, beauty, beautyService) = Seed(IndustryType.Beauty);
        Assert.Equal((null, null), await HairLengthRules.ForBookingAsync(beautyDb, beauty.Id, beautyService, "Long"));
    }

    [Fact]
    public async Task Availability_UsesDurationOfChosenLength()
    {
        var (db, tenant, service) = Seed();
        var date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7));
        db.BusinessHours.Add(new BusinessHours { TenantId = tenant.Id, DayOfWeek = date.DayOfWeek, OpenTime = new TimeOnly(9, 0), CloseTime = new TimeOnly(18, 0), IsOpen = true });
        db.SaveChanges();
        var availability = new AvailabilityService(db, NullLogger<AvailabilityService>.Instance, new TenantContext());

        Assert.Equal(75, (await availability.GetAvailableTimeSlotsAsync(service.Id, date, null, null, tenant.Slug, "Long")).ServiceDuration);
        Assert.Equal(45, (await availability.GetAvailableTimeSlotsAsync(service.Id, date, null, null, tenant.Slug)).ServiceDuration);
    }

    [Fact]
    public async Task ManualBooking_WithoutLength_IsRejectedForLengthPricedService()
    {
        var (db, tenant, service) = Seed();
        var ctx = new TenantContext();
        ctx.Set(tenant.Id, tenant.Slug, role: "TenantAdmin");
        var svc = new ManualBookingService(db, NullLogger<ManualBookingService>.Instance, TestServiceFactory.CreateEmailService(db), ctx, TestServiceFactory.CreateVoucherService(db));

        var dto = new CreateManualBookingDto(service.Id, DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd"), "10:00", "Lea", "Kundin", null, null, null, null, null);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CreateManualBookingAsync(dto));
        Assert.Contains("Haarlänge", ex.Message);
    }

    [Fact]
    public async Task PublicOptions_OnlyForHairdressers()
    {
        var (db, tenant, service) = Seed();
        var body = ((OkObjectResult)await new HairLengthController(db, new TenantContext()).GetPublic(tenant.Slug)).Value!;
        Assert.Equal(true, body.GetType().GetProperty("enabled")!.GetValue(body));
        var services = (System.Collections.IDictionary)body.GetType().GetProperty("services")!.GetValue(body)!;
        Assert.True(services.Contains(service.Id));

        var (beautyDb, beauty, _) = Seed(IndustryType.Beauty);
        var beautyBody = ((OkObjectResult)await new HairLengthController(beautyDb, new TenantContext()).GetPublic(beauty.Slug)).Value!;
        Assert.Equal(false, beautyBody.GetType().GetProperty("enabled")!.GetValue(beautyBody));
    }

    private static HairLengthController Admin(GentleBookDbContext db, Tenant tenant, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(tenant.Id, tenant.Slug, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", tenant.Id.ToString()),
        }, "TestAuth"));
        return new HairLengthController(db, ctx) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
    }

    [Fact]
    public async Task AdminSettings_ValidateAndSave_OnlyAdminsOfHairdressers()
    {
        var (db, tenant, service) = Seed();
        var admin = Admin(db, tenant);

        Assert.IsType<BadRequestObjectResult>(await admin.SaveService(service.Id, new HairLengthController.SaveHairLengthDto(true, null, null, null, null)));
        Assert.IsType<BadRequestObjectResult>(await admin.SaveService(service.Id, new HairLengthController.SaveHairLengthDto(true, 50m, 2, null, null)));
        Assert.IsType<OkObjectResult>(await admin.SaveService(service.Id, new HairLengthController.SaveHairLengthDto(true, 50m, 55, 65m, 70)));
        Assert.Equal(65m, (await db.Services.AsNoTracking().FirstAsync(s => s.Id == service.Id)).PriceLong);

        Assert.IsType<ForbidResult>(await Admin(db, tenant, "Employee").GetServices());
        var (beautyDb, beauty, _) = Seed(IndustryType.Beauty);
        Assert.IsType<NotFoundObjectResult>(await Admin(beautyDb, beauty).GetServices());
    }
}
