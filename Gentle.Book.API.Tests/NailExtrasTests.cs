using System.Text;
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

// Nails: Inspirationsfotos bei der Buchung + Design-Kartei (Farbkartei für Nagelstudios).
public class NailExtrasTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gb-insp-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed record Studio(GentleBookDbContext Db, Tenant Tenant, Booking Booking, Employee Employee);

    private static Studio Seed(IndustryType industry = IndustryType.Nail, DateTime? createdAt = null, DateOnly? date = null)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Professional, industry, name: "Nail Lounge");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Gel" };
        var service = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Neumodellage", DurationMinutes = 120, Price = 65m, IsActive = true };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Nina", LastName = "Kundin" };
        var employee = new Employee { TenantId = tenant.Id, Name = "Sara", IsActive = true };
        var booking = new Booking { TenantId = tenant.Id, CustomerId = customer.Id, ServiceId = service.Id, EmployeeId = employee.Id, Status = BookingStatus.Confirmed,
            BookingDate = date ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)), StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(12, 0),
            CreatedAt = createdAt ?? DateTime.UtcNow };
        db.AddRange(category, service, customer, employee, booking);
        db.SaveChanges();
        return new Studio(db, tenant, booking, employee);
    }

    private InspirationController Controller(Studio s, string? role = null, Guid? employeeId = null)
    {
        var ctx = new TenantContext();
        var http = new DefaultHttpContext();
        if (role != null)
        {
            ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: role);
            http.User = employeeId != null
                ? ClaimsPrincipalFactory.Employee(employeeId.Value, s.Tenant.Id, s.Tenant.Slug)
                : new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
                {
                    new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
                    new System.Security.Claims.Claim("role", role),
                    new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
                }, "TestAuth"));
        }
        return new InspirationController(s.Db, ctx, new InspirationImageStorage(_root)) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static IFormFile Image(string type = "image/jpeg") =>
        new FormFile(new MemoryStream(Encoding.ASCII.GetBytes("img")), 0, 3, "images", "x.jpg") { Headers = new HeaderDictionary(), ContentType = type };

    [Fact]
    public async Task Upload_RightAfterBooking_UpToThree_AssignedStaffCanSee()
    {
        var s = Seed();
        Assert.IsType<OkObjectResult>(await Controller(s).Upload(s.Booking.Id, new() { Image(), Image("image/png") }));
        Assert.IsType<BadRequestObjectResult>(await Controller(s).Upload(s.Booking.Id, new() { Image(), Image() })); // would be 4

        var list = ((OkObjectResult)await Controller(s, "Employee", s.Employee.Id).List(s.Booking.Id)).Value!;
        var images = (List<string>)list.GetType().GetProperty("images")!.GetValue(list)!;
        Assert.Equal(2, images.Count);
        Assert.IsType<PhysicalFileResult>(await Controller(s, "Employee", s.Employee.Id).GetImage(s.Booking.Id, images[0]));
        Assert.IsType<ForbidResult>(await Controller(s, "Employee", Guid.NewGuid()).List(s.Booking.Id)); // other employee
    }

    [Fact]
    public async Task Upload_ClosedAfterWindow_AndOnlyForNails()
    {
        var late = Seed(createdAt: DateTime.UtcNow.AddHours(-2));
        Assert.IsType<BadRequestObjectResult>(await Controller(late).Upload(late.Booking.Id, new() { Image() }));
        var beauty = Seed(IndustryType.Beauty);
        Assert.IsType<BadRequestObjectResult>(await Controller(beauty).Upload(beauty.Booking.Id, new() { Image() }));
        var nails = Seed();
        Assert.IsType<BadRequestObjectResult>(await Controller(nails).Upload(nails.Booking.Id, new() { Image("application/pdf") }));
    }

    [Fact]
    public async Task Cleanup_RemovesImages30DaysAfterAppointment()
    {
        var s = Seed(date: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-40)));
        await Controller(s).Upload(s.Booking.Id, new() { Image() });
        var storage = new InspirationImageStorage(_root);
        Assert.True(Directory.Exists(storage.FolderFor(s.Tenant.Id, s.Booking.Id)));

        Assert.Equal(1, await storage.CleanupAsync(s.Db, DateOnly.FromDateTime(DateTime.UtcNow)));
        Assert.False(Directory.Exists(storage.FolderFor(s.Tenant.Id, s.Booking.Id)));
        Assert.Empty((await s.Db.Bookings.AsNoTracking().FirstAsync()).InspirationImages);
    }

    [Fact]
    public async Task DesignKartei_ForNailStudios_UsesNailTechniques()
    {
        var s = Seed();
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: "TenantAdmin");
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", "TenantAdmin"),
            new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
        }, "TestAuth"));
        var controller = new ColorRecordsController(s.Db, ctx) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
        var body = ((OkObjectResult)await controller.GetForCustomer(s.Booking.CustomerId)).Value!;
        Assert.Equal("Nail", body.GetType().GetProperty("kind")!.GetValue(body));
        Assert.Contains("Gel", (string[])body.GetType().GetProperty("techniques")!.GetValue(body)!);
    }
}
