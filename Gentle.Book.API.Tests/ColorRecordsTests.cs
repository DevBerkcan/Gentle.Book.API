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

// Farbkartei (Friseur): industry + plan gate, admin vs. employee access, and that formulas
// follow the customer on merge and disappear on erasure.
public class ColorRecordsTests
{
    private sealed record Salon(string DbName, Tenant Tenant, Customer Customer, Employee Stylist, Employee Other, Booking StylistBooking, Booking OtherBooking);

    private static Salon Seed(IndustryType industry = IndustryType.Hairdresser, SubscriptionPlan plan = SubscriptionPlan.Professional)
    {
        var dbName = Guid.NewGuid().ToString();
        using var db = TestDbContextFactory.Create(dbName);
        var tenant = new Tenant { Name = "Salon Schnitt", Slug = "salon-" + Guid.NewGuid().ToString()[..6], IsActive = true, IndustryType = industry };
        db.Tenants.Add(tenant);
        db.Subscriptions.Add(new Subscription { TenantId = tenant.Id, Plan = plan, Status = SubscriptionStatus.Active });
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Farbe" };
        var service = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Ansatzfarbe", DurationMinutes = 90, Price = 65m, IsActive = true };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Lea", LastName = "Kundin", Email = "lea@example.de" };
        var stylist = new Employee { TenantId = tenant.Id, Name = "Mara", IsActive = true };
        var other = new Employee { TenantId = tenant.Id, Name = "Tom", IsActive = true };
        db.AddRange(category, service, customer, stylist, other);
        var b1 = new Booking { TenantId = tenant.Id, CustomerId = customer.Id, ServiceId = service.Id, EmployeeId = stylist.Id, Status = BookingStatus.Confirmed,
            BookingDate = DateOnly.FromDateTime(DateTime.UtcNow), StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 30) };
        var b2 = new Booking { TenantId = tenant.Id, CustomerId = customer.Id, ServiceId = service.Id, EmployeeId = other.Id, Status = BookingStatus.Confirmed,
            BookingDate = DateOnly.FromDateTime(DateTime.UtcNow), StartTime = new TimeOnly(14, 0), EndTime = new TimeOnly(15, 30) };
        db.Bookings.AddRange(b1, b2);
        db.SaveChanges();
        return new Salon(dbName, tenant, customer, stylist, other, b1, b2);
    }

    private static ColorRecordsController Controller(Salon s, string role = "TenantAdmin", Guid? employeeId = null)
    {
        var db = TestDbContextFactory.Create(s.DbName);
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, isSuperAdmin: false, role: role);
        var claims = new List<System.Security.Claims.Claim>
        {
            new("sub", Guid.NewGuid().ToString()),
            new("role", role),
            new("tenantId", s.Tenant.Id.ToString()),
        };
        var user = employeeId != null
            ? ClaimsPrincipalFactory.Employee(employeeId.Value, s.Tenant.Id, s.Tenant.Slug)
            : new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(claims, "TestAuth"));
        return new ColorRecordsController(db, ctx) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
    }

    private static ColorRecordsController Stylist(Salon s, Employee e)
    {
        var c = Controller(s, "Employee", e.Id);
        return c;
    }

    private static ColorRecordsController.SaveColorRecordDto Formula(Guid? customerId = null, Guid? bookingId = null) => new(
        customerId, bookingId, null, "Ansatz", "Wella Koleston",
        new() { new("7/1", "30 g"), new("7/0", "30 g") }, "6 %", "1:1", 35, "Ansatz", "6 / 30 % grau", "7/1", "gleichmäßig, Grau gut abgedeckt", null);

    private static Guid IdOf(IActionResult r) => (Guid)((OkObjectResult)r).Value!.GetType().GetProperty("Id")!.GetValue(((OkObjectResult)r).Value)!;

    [Fact]
    public async Task OnlyForHairdressers_AndFromPro()
    {
        var beauty = Seed(IndustryType.Beauty);
        Assert.IsType<NotFoundObjectResult>(await Controller(beauty).GetForCustomer(beauty.Customer.Id));

        var starter = Seed(plan: SubscriptionPlan.Starter);
        Assert.Equal(402, ((ObjectResult)await Controller(starter).GetForCustomer(starter.Customer.Id)).StatusCode);

        var pro = Seed();
        Assert.IsType<OkObjectResult>(await Controller(pro).GetForCustomer(pro.Customer.Id));
    }

    [Fact]
    public async Task Admin_CreatesFormulaForCustomer_WithComponents()
    {
        var s = Seed();
        var created = await Controller(s).Create(Formula(customerId: s.Customer.Id));
        Assert.IsType<OkObjectResult>(created);

        using var db = TestDbContextFactory.Create(s.DbName);
        var r = await db.ColorRecords.SingleAsync();
        Assert.Equal(2, r.Components.Count);
        Assert.Equal("7/1", r.Components[0].Shade);
        Assert.Equal("6 %", r.Developer);
    }

    [Fact]
    public async Task Stylist_WorksFromOwnAppointmentOnly()
    {
        var s = Seed();
        var mara = Stylist(s, s.Stylist);

        Assert.IsType<OkObjectResult>(await mara.GetForBooking(s.StylistBooking.Id));
        Assert.IsType<ForbidResult>(await mara.GetForBooking(s.OtherBooking.Id));
        Assert.IsType<ForbidResult>(await mara.GetForCustomer(s.Customer.Id));               // no browsing the customer list
        Assert.IsType<BadRequestObjectResult>(await mara.Create(Formula(customerId: s.Customer.Id))); // must go via appointment

        var created = await mara.Create(Formula(bookingId: s.StylistBooking.Id));
        Assert.IsType<OkObjectResult>(created);
        using var db = TestDbContextFactory.Create(s.DbName);
        var r = await db.ColorRecords.SingleAsync();
        Assert.Equal(s.Customer.Id, r.CustomerId);
        Assert.Equal("Mara", r.EmployeeName);
    }

    [Fact]
    public async Task Stylist_CannotChangeColleaguesFormula()
    {
        var s = Seed();
        var tomsId = IdOf(await Stylist(s, s.Other).Create(Formula(bookingId: s.OtherBooking.Id)));

        var mara = Stylist(s, s.Stylist);
        Assert.Equal(403, ((ObjectResult)await mara.Update(tomsId, Formula())).StatusCode);
        Assert.Equal(403, ((ObjectResult)await mara.Delete(tomsId)).StatusCode);

        Assert.IsType<NoContentResult>(await Controller(s).Delete(tomsId)); // admin may
    }

    [Fact]
    public async Task Validation_RejectsMissingTechniqueAndFutureDate()
    {
        var s = Seed();
        var c = Controller(s);
        Assert.IsType<BadRequestObjectResult>(await c.Create(Formula(customerId: s.Customer.Id) with { Technique = " " }));
        Assert.IsType<BadRequestObjectResult>(await c.Create(Formula(customerId: s.Customer.Id) with { AppliedOn = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd") }));
    }

    [Fact]
    public async Task OtherSalonsCustomer_IsNotFound()
    {
        var a = Seed();
        var b = Seed();
        Assert.IsType<NotFoundObjectResult>(await Controller(a).Create(Formula(customerId: b.Customer.Id)));
        Assert.IsType<NotFoundObjectResult>(await Controller(a).GetForBooking(b.StylistBooking.Id));
    }

    [Fact]
    public async Task Erasure_DeletesFormulas()
    {
        var s = Seed();
        await Controller(s).Create(Formula(customerId: s.Customer.Id));

        using var db = TestDbContextFactory.Create(s.DbName);
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, isSuperAdmin: false, role: "TenantAdmin");
        await new CustomerService(db, NullLogger<CustomerService>.Instance, ctx, TestServiceFactory.CreateEmailService(db))
            .DeleteCustomerAsync(s.Customer.Id, null, isAdmin: true);

        Assert.Empty(await db.ColorRecords.ToListAsync());
    }
}
