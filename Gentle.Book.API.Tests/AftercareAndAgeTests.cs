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

// Pflegehinweise nach dem Termin + Mindestalter pro Leistung.
public class AftercareAndAgeTests
{
    private sealed record Studio(GentleBookDbContext Db, Tenant Tenant, Service Tattoo, Customer Customer);

    private static Studio Seed()
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, IndustryType.Tattoo, name: "Ink Studio");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Tattoo" };
        var tattoo = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Tattoo-Sitzung", DurationMinutes = 180, Price = 300m, IsActive = true,
            MinimumAge = 18, AftercareText = "2 Wochen keine Sonne, kein Schwimmbad, 3x täglich eincremen." };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Max", LastName = "Kunde", Email = "max@example.de" };
        db.AddRange(category, tattoo, customer);
        db.SaveChanges();
        return new Studio(db, tenant, tattoo, customer);
    }

    private static Booking Book(Studio s, DateOnly date, BookingStatus status, Service? service = null)
    {
        var b = new Booking { TenantId = s.Tenant.Id, CustomerId = s.Customer.Id, ServiceId = (service ?? s.Tattoo).Id, Status = status,
            BookingDate = date, StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(13, 0) };
        s.Db.Bookings.Add(b);
        s.Db.SaveChanges();
        return b;
    }

    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    [Fact]
    public async Task Aftercare_QueuedOnceForRecentlyCompleted_WithText()
    {
        var s = Seed();
        var done = Book(s, Today, BookingStatus.Completed);
        Book(s, Today, BookingStatus.Confirmed);                     // not completed
        Book(s, Today.AddDays(-30), BookingStatus.Completed);         // too old — never backfilled
        var plain = new Service { TenantId = s.Tenant.Id, CategoryId = s.Tattoo.CategoryId, Name = "Beratung", DurationMinutes = 30, Price = 0m, IsActive = true };
        s.Db.Services.Add(plain);
        s.Db.SaveChanges();
        Book(s, Today, BookingStatus.Completed, plain);               // no aftercare text

        var jobs = new FakeBackgroundJobClient();
        Assert.Equal(1, await AftercareMailService.QueuePendingAsync(s.Db, jobs, Today));
        Assert.NotNull((await s.Db.Bookings.AsNoTracking().FirstAsync(b => b.Id == done.Id)).AftercareSentAt);

        Assert.Equal(0, await AftercareMailService.QueuePendingAsync(s.Db, jobs, Today)); // not twice
        Assert.Single(jobs.CreatedJobs);
    }

    private static ServiceExtrasController Admin(Studio s, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
        }, "TestAuth"));
        return new ServiceExtrasController(s.Db, ctx) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
    }

    [Fact]
    public async Task Settings_Validate_AndPublicListsMinimumAge()
    {
        var s = Seed();
        Assert.IsType<BadRequestObjectResult>(await Admin(s).SetService(s.Tattoo.Id, new ServiceExtrasController.SaveServiceExtrasDto(0, null)));
        Assert.IsType<OkObjectResult>(await Admin(s).SetService(s.Tattoo.Id, new ServiceExtrasController.SaveServiceExtrasDto(16, "  ")));
        var saved = await s.Db.Services.AsNoTracking().FirstAsync(x => x.Id == s.Tattoo.Id);
        Assert.Equal(16, saved.MinimumAge);
        Assert.Null(saved.AftercareText);

        var body = ((OkObjectResult)await new ServiceExtrasController(s.Db, new TenantContext()).GetPublic(s.Tenant.Slug)).Value!;
        var ages = (System.Collections.IDictionary)body.GetType().GetProperty("minimumAge")!.GetValue(body)!;
        Assert.Equal(16, ages[s.Tattoo.Id]);

        Assert.IsType<ForbidResult>(await Admin(s, "Employee").GetServices());
    }
}
