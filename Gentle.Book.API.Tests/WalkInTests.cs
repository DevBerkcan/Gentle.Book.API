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

// Walk-in-Warteschlange (Barbershop).
public class WalkInTests
{
    [Fact]
    public void EstimateWaits_SharesMinutesAheadByStaff()
    {
        var cut = Guid.NewGuid();
        var durations = new Dictionary<Guid, int> { [cut] = 30 };
        var list = new List<WalkInEntry>
        {
            new() { Name = "A", ServiceId = cut },
            new() { Name = "B", ServiceId = cut },
            new() { Name = "C" },               // unknown service → default 30
        };
        var r = WalkInController.EstimateWaits(list, durations, staff: 2, out var next);
        Assert.Equal(new[] { 1, 2, 3 }, r.Select(x => x.Position));
        Assert.Equal(new[] { 0, 15, 30 }, r.Select(x => x.EstimatedMinutes));
        Assert.Equal(45, next);
    }

    private sealed record Shop(GentleBookDbContext Db, Tenant Tenant);

    private static Shop Seed(IndustryType industry = IndustryType.Barbershop, bool enabled = true, bool openNow = true)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, industry, name: "Barber Bros");
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = "Barber Bros", TimeZone = "Europe/Berlin", WalkInEnabled = enabled });
        db.Employees.Add(new Employee { TenantId = tenant.Id, Name = "Ali", IsActive = true });
        var (today, _) = CustomerMarketingRules.StudioNow();
        db.BusinessHours.Add(new BusinessHours
        {
            TenantId = tenant.Id, DayOfWeek = today.DayOfWeek, IsOpen = openNow,
            OpenTime = new TimeOnly(0, 0), CloseTime = new TimeOnly(23, 59, 59),
        });
        db.SaveChanges();
        return new Shop(db, tenant);
    }

    private static WalkInController Public(Shop s) =>
        new(s.Db, new TenantContext(), new FakeBackgroundJobClient()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static WalkInController Staff(Shop s, string role, FakeBackgroundJobClient? jobs = null)
    {
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
        }, "TestAuth"));
        return new WalkInController(s.Db, ctx, jobs ?? new FakeBackgroundJobClient()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
    }

    private static object? Prop(object o, string n) => o.GetType().GetProperty(n)!.GetValue(o);

    [Fact]
    public async Task Join_ThenTicketShowsPosition_ThenCalled_SendsMail()
    {
        var s = Seed();
        var first = (string)Prop(((OkObjectResult)await Public(s).Join(s.Tenant.Slug, new("Jonas", null, null, null))).Value!, "token")!;
        var second = (string)Prop(((OkObjectResult)await Public(s).Join(s.Tenant.Slug, new("Murat", null, "murat@example.de", null))).Value!, "token")!;

        var ticket = ((OkObjectResult)await Public(s).GetTicket(second)).Value!;
        Assert.Equal(2, Prop(ticket, "position"));
        Assert.Equal(30, Prop(ticket, "estimatedMinutes"));

        var jobs = new FakeBackgroundJobClient();
        var murat = await s.Db.WalkInEntries.FirstAsync(w => w.Token == second);
        Assert.IsType<OkObjectResult>(await Staff(s, "Employee", jobs).SetStatus(murat.Id, new("Called")));
        Assert.Single(jobs.CreatedJobs); // Murat gave an email

        var afterCall = ((OkObjectResult)await Public(s).GetTicket(second)).Value!;
        Assert.Equal("Called", Prop(afterCall, "status"));
        Assert.Equal(1, Prop(((OkObjectResult)await Public(s).GetTicket(first)).Value!, "position"));
    }

    [Fact]
    public async Task Join_RejectedWhenClosed_SwitchedOff_OrNotBarbershop()
    {
        var closed = Seed(openNow: false);
        Assert.IsType<BadRequestObjectResult>(await Public(closed).Join(closed.Tenant.Slug, new("A", null, null, null)));
        var off = Seed(enabled: false);
        Assert.IsType<BadRequestObjectResult>(await Public(off).Join(off.Tenant.Slug, new("A", null, null, null)));
        var hair = Seed(IndustryType.Hairdresser);
        Assert.IsType<BadRequestObjectResult>(await Public(hair).Join(hair.Tenant.Slug, new("A", null, null, null)));
    }

    [Fact]
    public async Task Leave_RemovesFromQueue()
    {
        var s = Seed();
        var token = (string)Prop(((OkObjectResult)await Public(s).Join(s.Tenant.Slug, new("Jonas", null, null, null))).Value!, "token")!;
        await Public(s).Leave(token);
        var status = ((OkObjectResult)await Public(s).GetPublicStatus(s.Tenant.Slug)).Value!;
        Assert.Equal(0, Prop(status, "waiting"));
    }

    [Fact]
    public async Task OnlyOwnerSwitches_StaffManagesQueue()
    {
        var s = Seed(enabled: false);
        Assert.IsType<ForbidResult>(await Staff(s, "Employee").UpdateSettings(new(true)));
        Assert.IsType<OkObjectResult>(await Staff(s, "TenantAdmin").UpdateSettings(new(true)));
        Assert.IsType<OkObjectResult>(await Staff(s, "Employee").AddAtCounter(new("Kunde am Tresen", null, null, null)));
        var queue = ((OkObjectResult)await Staff(s, "Employee").GetQueue()).Value!;
        Assert.Single(((System.Collections.IEnumerable)Prop(queue, "waiting")!).Cast<object>());
    }
}
