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

// Verordnungen & Serientermine (Physio).
public class PrescriptionsTests
{
    private sealed record Praxis(GentleBookDbContext Db, Tenant Tenant, Service Kg, Customer Patient, Employee Therapist);

    private static Praxis Seed(IndustryType industry = IndustryType.Physio, SubscriptionPlan plan = SubscriptionPlan.Professional)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, plan, industry, name: "Praxis Bewegung");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Krankengymnastik" };
        var kg = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "KG 30 Min", DurationMinutes = 30, Price = 25m, IsActive = true };
        var patient = new Customer { TenantId = tenant.Id, FirstName = "Paul", LastName = "Patient" };
        var therapist = new Employee { TenantId = tenant.Id, Name = "Tina", IsActive = true };
        db.AddRange(category, kg, patient, therapist);
        // Therapist works every day 08–18, so the series test doesn't depend on the weekday.
        foreach (var day in Enum.GetValues<DayOfWeek>())
            db.EmployeeSchedules.Add(new EmployeeSchedule { TenantId = tenant.Id, EmployeeId = therapist.Id, DayOfWeek = day, IsWorkingDay = true, StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(18, 0) });
        db.SaveChanges();
        return new Praxis(db, tenant, kg, patient, therapist);
    }

    private static PrescriptionsController Controller(Praxis s, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
        }, "TestAuth"));
        var availability = new AvailabilityService(s.Db, NullLogger<AvailabilityService>.Instance, ctx);
        return new PrescriptionsController(s.Db, ctx, availability) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
    }

    private static PrescriptionsController.SavePrescriptionDto Rx(Praxis s, int units = 6) =>
        new(s.Patient.Id, DateTime.UtcNow.ToString("yyyy-MM-dd"), null, "Dr. Huber", "KG", s.Kg.Id, units, "2x pro Woche", "Kasse", null);

    private static Guid IdOf(IActionResult r) => (Guid)((OkObjectResult)r).Value!.GetType().GetProperty("Id")!.GetValue(((OkObjectResult)r).Value)!;
    private static object? Prop(object o, string n) => o.GetType().GetProperty(n)!.GetValue(o);

    [Fact]
    public async Task OnlyPhysio_AndAdmins()
    {
        var beauty = Seed(IndustryType.Beauty);
        Assert.IsType<NotFoundObjectResult>(await Controller(beauty).GetForCustomer(beauty.Patient.Id));
        var physio = Seed();
        Assert.IsType<ForbidResult>(await Controller(physio, "Employee").GetForCustomer(physio.Patient.Id));
    }

    [Fact]
    public async Task Create_SetsStartByDefault_AndValidates()
    {
        var s = Seed();
        var c = Controller(s);
        Assert.IsType<BadRequestObjectResult>(await c.Create(Rx(s) with { Units = 0 }));
        Assert.IsType<BadRequestObjectResult>(await c.Create(Rx(s) with { PayerType = "Irgendwas" }));

        var id = IdOf(await c.Create(Rx(s)));
        var p = await s.Db.Prescriptions.AsNoTracking().FirstAsync(x => x.Id == id);
        Assert.Equal(p.IssuedOn.AddDays(28), p.StartBy);
    }

    [Fact]
    public async Task Series_BooksFreeDates_SkipsBusyOnes_AndCountsUnits()
    {
        var s = Seed();
        var c = Controller(s);
        var id = IdOf(await c.Create(Rx(s)));
        var first = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3));

        // Busy on the 2nd date (another booking of the therapist at 10:00).
        var other = new Customer { TenantId = s.Tenant.Id, FirstName = "Olga", LastName = "Anders" };
        s.Db.Customers.Add(other);
        s.Db.Bookings.Add(new Booking { TenantId = s.Tenant.Id, CustomerId = other.Id, ServiceId = s.Kg.Id, EmployeeId = s.Therapist.Id, Status = BookingStatus.Confirmed,
            BookingDate = first.AddDays(7), StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(10, 30) });
        s.Db.SaveChanges();

        var series = new PrescriptionsController.SeriesDto(first.ToString("yyyy-MM-dd"), "10:00", 7, 3, s.Therapist.Id);
        var preview = ((System.Collections.IEnumerable)((OkObjectResult)await c.PreviewSeries(id, series)).Value!).Cast<object>().ToList();
        Assert.Equal(new[] { true, false, true }, preview.Select(x => (bool)Prop(x, "available")!));

        var result = ((OkObjectResult)await c.CreateSeries(id, series)).Value!;
        Assert.Equal(2, ((System.Collections.IEnumerable)Prop(result, "created")!).Cast<object>().Count());
        var rx = Prop(result, "prescription")!;
        Assert.Equal(2, Prop(rx, "used"));
        Assert.Equal(4, Prop(rx, "remaining"));
        Assert.Equal(2, await s.Db.Bookings.CountAsync(b => b.PrescriptionId == id));

        // Bookings attached → can't delete, only close.
        Assert.IsType<ConflictObjectResult>(await c.Delete(id));
    }

    [Fact]
    public async Task Series_NeedsServiceOnPrescription()
    {
        var s = Seed();
        var c = Controller(s);
        var id = IdOf(await c.Create(Rx(s) with { ServiceId = null }));
        var series = new PrescriptionsController.SeriesDto(DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd"), "10:00", 7, 2, s.Therapist.Id);
        Assert.IsType<BadRequestObjectResult>(await c.PreviewSeries(id, series));
    }

    [Fact]
    public async Task Insurance_OnlyKnownTypes()
    {
        var s = Seed();
        var c = Controller(s);
        Assert.IsType<BadRequestObjectResult>(await c.SetInsurance(s.Patient.Id, new PrescriptionsController.SetInsuranceDto("AOK")));
        Assert.IsType<OkObjectResult>(await c.SetInsurance(s.Patient.Id, new PrescriptionsController.SetInsuranceDto("Privat")));
        Assert.Equal("Privat", (await s.Db.Customers.AsNoTracking().FirstAsync(x => x.Id == s.Patient.Id)).InsuranceType);
    }
}
