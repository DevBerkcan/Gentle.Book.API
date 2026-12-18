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

// Auffüll-Regel (Nails): "Auffüllen" only within the window after the last Modellage/Auffüllen.
public class FollowUpRuleTests
{
    private sealed record Studio(GentleBookDbContext Db, Tenant Tenant, Service Modellage, Service Auffuellen, Customer Customer);

    private static Studio Seed(IndustryType industry = IndustryType.Nail)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, industry, name: "Nagelstudio");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Gel" };
        var modellage = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Neumodellage", DurationMinutes = 120, Price = 65m, IsActive = true };
        var auffuellen = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Auffüllen", DurationMinutes = 90, Price = 45m, IsActive = true,
            FollowUpMaxDays = 28, FollowUpOfServiceIds = new() { modellage.Id } };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Nina", LastName = "Kundin", Email = "nina@example.de" };
        db.AddRange(category, modellage, auffuellen, customer);
        db.SaveChanges();
        return new Studio(db, tenant, modellage, auffuellen, customer);
    }

    private static void Book(Studio s, Service service, DateOnly date, BookingStatus status = BookingStatus.Completed)
    {
        s.Db.Bookings.Add(new Booking { TenantId = s.Tenant.Id, CustomerId = s.Customer.Id, ServiceId = service.Id, Status = status,
            BookingDate = date, StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 0) });
        s.Db.SaveChanges();
    }

    private static readonly DateOnly D = new(2027, 3, 1);

    [Fact]
    public async Task WithinWindowAfterModellage_IsFine()
    {
        var s = Seed();
        Book(s, s.Modellage, D);
        Assert.Null(await FollowUpRules.ValidateAsync(s.Db, s.Tenant.Id, s.Auffuellen, s.Customer.Id, D.AddDays(28)));
    }

    [Fact]
    public async Task TooLate_OrNeverHadModellage_IsRejected_NamingTheAlternative()
    {
        var s = Seed();
        var never = await FollowUpRules.ValidateAsync(s.Db, s.Tenant.Id, s.Auffuellen, s.Customer.Id, D);
        Assert.Contains("Neumodellage", never);

        Book(s, s.Modellage, D);
        var late = await FollowUpRules.ValidateAsync(s.Db, s.Tenant.Id, s.Auffuellen, s.Customer.Id, D.AddDays(40));
        Assert.Contains("4 Wochen", late);
        Assert.Contains(D.ToString("dd.MM.yyyy"), late);
    }

    [Fact]
    public async Task PreviousAuffuellen_AlsoCounts_ButCancelledDoesNot()
    {
        var s = Seed();
        Book(s, s.Auffuellen, D);
        Assert.Null(await FollowUpRules.ValidateAsync(s.Db, s.Tenant.Id, s.Auffuellen, s.Customer.Id, D.AddDays(21)));

        var t = Seed();
        Book(t, t.Modellage, D, BookingStatus.Cancelled);
        Assert.NotNull(await FollowUpRules.ValidateAsync(t.Db, t.Tenant.Id, t.Auffuellen, t.Customer.Id, D.AddDays(7)));
    }

    [Fact]
    public async Task OtherIndustries_AreNotAffected()
    {
        var s = Seed(IndustryType.Beauty);
        Assert.Null(await FollowUpRules.ValidateAsync(s.Db, s.Tenant.Id, s.Auffuellen, s.Customer.Id, D));
    }

    private static FollowUpRuleController Admin(Studio s, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
        }, "TestAuth"));
        return new FollowUpRuleController(s.Db, ctx) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
    }

    [Fact]
    public async Task AdminSetting_NeedsPredecessor_AndClears()
    {
        var s = Seed();
        Assert.IsType<BadRequestObjectResult>(await Admin(s).SetService(s.Auffuellen.Id, new FollowUpRuleController.SetFollowUpDto(28, new() { s.Auffuellen.Id })));
        Assert.IsType<OkObjectResult>(await Admin(s).SetService(s.Auffuellen.Id, new FollowUpRuleController.SetFollowUpDto(21, new() { s.Modellage.Id })));
        Assert.Equal(21, (await s.Db.Services.AsNoTracking().FirstAsync(x => x.Id == s.Auffuellen.Id)).FollowUpMaxDays);

        Assert.IsType<OkObjectResult>(await Admin(s).SetService(s.Auffuellen.Id, new FollowUpRuleController.SetFollowUpDto(null, null)));
        var cleared = await s.Db.Services.AsNoTracking().FirstAsync(x => x.Id == s.Auffuellen.Id);
        Assert.Null(cleared.FollowUpMaxDays);
        Assert.Empty(cleared.FollowUpOfServiceIds);

        Assert.IsType<ForbidResult>(await Admin(s, "Employee").GetServices());
    }

    [Fact]
    public void Violation_IsOverridableBookingRule() =>
        Assert.Equal("follow_up", new FollowUpViolationException("x").Code);
}
