using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Controllers;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gentle.Book.API.Tests;

// Mindestabstand zwischen Behandlungen (Beauty): the rule both ways, which bookings count,
// industry scope, manual-booking override, and the admin setting.
public class MinIntervalTests
{
    private sealed record Studio(GentleBookDbContext Db, Tenant Tenant, Service Laser, Customer Customer);

    private static Studio Seed(IndustryType industry = IndustryType.Beauty, int? days = 28)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, industry, name: "Studio Abstand");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Laser" };
        var laser = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Laser Achseln", DurationMinutes = 30, Price = 80m, IsActive = true, MinIntervalDays = days };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Lena", LastName = "Kunde", Email = "lena@example.de" };
        db.AddRange(category, laser, customer);
        db.SaveChanges();
        return new Studio(db, tenant, laser, customer);
    }

    private static void Book(Studio s, DateOnly date, BookingStatus status = BookingStatus.Completed, Service? service = null) =>
        Add(s.Db, new Booking
        {
            TenantId = s.Tenant.Id, CustomerId = s.Customer.Id, ServiceId = (service ?? s.Laser).Id, Status = status,
            BookingDate = date, StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(10, 30),
        });

    private static void Add(GentleBookDbContext db, Booking b) { db.Bookings.Add(b); db.SaveChanges(); }

    private static readonly DateOnly D = new(2027, 3, 1);

    [Fact]
    public async Task TooSoonAfterLastTreatment_IsRejected_WithEarliestDate()
    {
        var s = Seed();
        Book(s, D);
        var error = await MinIntervalRules.ValidateAsync(s.Db, s.Tenant.Id, s.Laser, s.Customer.Id, D.AddDays(20));
        Assert.NotNull(error);
        Assert.Contains("28 Tage", error);
        Assert.Contains(D.AddDays(28).ToString("dd.MM.yyyy"), error);

        Assert.Null(await MinIntervalRules.ValidateAsync(s.Db, s.Tenant.Id, s.Laser, s.Customer.Id, D.AddDays(28)));
    }

    [Fact]
    public async Task TooCloseBeforeAnExistingFutureBooking_IsRejectedToo()
    {
        var s = Seed();
        Book(s, D, BookingStatus.Confirmed);
        Assert.NotNull(await MinIntervalRules.ValidateAsync(s.Db, s.Tenant.Id, s.Laser, s.Customer.Id, D.AddDays(-10)));
    }

    [Fact]
    public async Task CancelledNoShowAndOtherServices_DoNotCount()
    {
        var s = Seed();
        Book(s, D, BookingStatus.Cancelled);
        Book(s, D.AddDays(1), BookingStatus.NoShow);
        var other = new Service { TenantId = s.Tenant.Id, CategoryId = s.Laser.CategoryId, Name = "Laser Beine", DurationMinutes = 60, Price = 150m, IsActive = true };
        s.Db.Services.Add(other);
        s.Db.SaveChanges();
        Book(s, D.AddDays(2), service: other);

        Assert.Null(await MinIntervalRules.ValidateAsync(s.Db, s.Tenant.Id, s.Laser, s.Customer.Id, D.AddDays(3)));
    }

    [Fact]
    public async Task NoRule_OrNotBeauty_IsIgnored()
    {
        var none = Seed(days: null);
        Book(none, D);
        Assert.Null(await MinIntervalRules.ValidateAsync(none.Db, none.Tenant.Id, none.Laser, none.Customer.Id, D.AddDays(1)));

        var hair = Seed(IndustryType.Hairdresser);
        Book(hair, D);
        Assert.Null(await MinIntervalRules.ValidateAsync(hair.Db, hair.Tenant.Id, hair.Laser, hair.Customer.Id, D.AddDays(1)));
    }

    [Fact]
    public void Violation_IsAConflict_ThatAdminsCanOverride() =>
        // AdminController maps it to 409 with code "min_interval" (other InvalidOperationExceptions stay plain 409s).
        Assert.IsAssignableFrom<InvalidOperationException>(new MinIntervalViolationException("x"));

    private static MinIntervalController Admin(Studio s, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
        }, "TestAuth"));
        return new MinIntervalController(s.Db, ctx) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
    }

    [Fact]
    public async Task AdminSetting_ValidatesRange_AndIsBeautyAndAdminOnly()
    {
        var s = Seed(days: null);
        Assert.IsType<BadRequestObjectResult>(await Admin(s).SetService(s.Laser.Id, new MinIntervalController.SetMinIntervalDto(0)));
        Assert.IsType<OkObjectResult>(await Admin(s).SetService(s.Laser.Id, new MinIntervalController.SetMinIntervalDto(42)));
        Assert.Equal(42, (await s.Db.Services.AsNoTracking().FirstAsync(x => x.Id == s.Laser.Id)).MinIntervalDays);
        Assert.IsType<OkObjectResult>(await Admin(s).SetService(s.Laser.Id, new MinIntervalController.SetMinIntervalDto(null)));

        Assert.IsType<ForbidResult>(await Admin(s, "Employee").GetServices());
        var hair = Seed(IndustryType.Hairdresser);
        Assert.IsType<NotFoundObjectResult>(await Admin(hair).GetServices());
    }
}
