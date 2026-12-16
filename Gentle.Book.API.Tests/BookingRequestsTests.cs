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

// Anfragen mit Referenzbildern (Tattoo): private image storage, validation, staff access, cleanup.
public class BookingRequestsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gb-requests-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed record Studio(GentleBookDbContext Db, Tenant Tenant);

    private static Studio Seed(IndustryType industry = IndustryType.Tattoo, bool enabled = true)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, industry, name: "Ink Studio");
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = "Ink Studio", TimeZone = "Europe/Berlin", RequestsEnabled = enabled });
        db.SaveChanges();
        return new Studio(db, tenant);
    }

    private BookingRequestsController Controller(Studio s, string? role = null, FakeBackgroundJobClient? jobs = null)
    {
        var ctx = new TenantContext();
        var http = new DefaultHttpContext();
        if (role != null)
        {
            ctx.Set(s.Tenant.Id, s.Tenant.Slug, role: role);
            http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
            {
                new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
                new System.Security.Claims.Claim("role", role),
                new System.Security.Claims.Claim("tenantId", s.Tenant.Id.ToString()),
            }, "TestAuth"));
        }
        return new BookingRequestsController(s.Db, ctx, new BookingRequestStorage(_root), jobs ?? new FakeBackgroundJobClient())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static IFormFile Image(string contentType = "image/png", int bytes = 10) =>
        new FormFile(new MemoryStream(Encoding.ASCII.GetBytes(new string('x', bytes))), 0, bytes, "images", "ref.png")
        { Headers = new HeaderDictionary(), ContentType = contentType };

    private Task<IActionResult> Send(Studio s, List<IFormFile>? images = null, bool age = true, string email = "lea@example.de") =>
        Controller(s).Create(s.Tenant.Slug, "Lea", email, null, "Kleine Rose am Handgelenk, feine Linien", "Handgelenk", "5 cm", "Fineline", null, age, images);

    [Fact]
    public async Task Create_StoresImagesPrivately_AndQueuesMails()
    {
        var s = Seed();
        var jobs = new FakeBackgroundJobClient();
        var result = await Controller(s, jobs: jobs).Create(s.Tenant.Slug, "Lea", "lea@example.de", null, "Rose", "Handgelenk", "5 cm", null, null, true, new() { Image(), Image("image/jpeg") });
        Assert.IsType<OkObjectResult>(result);
        Assert.Single(jobs.CreatedJobs);

        var r = await s.Db.BookingRequests.SingleAsync();
        Assert.Equal(2, r.ImageFiles.Count);
        var storage = new BookingRequestStorage(_root);
        Assert.All(r.ImageFiles, f => Assert.NotNull(storage.PathFor(r, f)));
        Assert.DoesNotContain("wwwroot", storage.FolderFor(r.TenantId, r.Id));
        Assert.Null(storage.PathFor(r, "../../secret.png"));
    }

    [Fact]
    public async Task Create_Validates_AgeFilesAndFeature()
    {
        Assert.IsType<BadRequestObjectResult>(await Send(Seed(), age: false));
        Assert.IsType<BadRequestObjectResult>(await Send(Seed(), new() { Image("application/pdf") }));
        Assert.IsType<BadRequestObjectResult>(await Send(Seed(), Enumerable.Range(0, 6).Select(_ => Image()).ToList()));
        Assert.IsType<BadRequestObjectResult>(await Send(Seed(enabled: false)));
        Assert.IsType<BadRequestObjectResult>(await Send(Seed(IndustryType.Beauty)));
    }

    [Fact]
    public async Task Create_LimitsRequestsPerEmailPerDay()
    {
        var s = Seed();
        for (var i = 0; i < 3; i++) Assert.IsType<OkObjectResult>(await Send(s));
        Assert.IsType<ConflictObjectResult>(await Send(s));
    }

    [Fact]
    public async Task Staff_ListsAndReplies_ImagesOnlyForStaff()
    {
        var s = Seed();
        await Send(s, new() { Image() });
        var r = await s.Db.BookingRequests.SingleAsync();

        var jobs = new FakeBackgroundJobClient();
        Assert.IsType<OkObjectResult>(await Controller(s, "Employee", jobs).Reply(r.Id, new("Gern! Termin ca. 1,5 Std.", 120, 180, true)));
        Assert.Single(jobs.CreatedJobs);
        Assert.Equal("Answered", (await s.Db.BookingRequests.AsNoTracking().SingleAsync()).Status);

        Assert.IsType<BadRequestObjectResult>(await Controller(s, "TenantAdmin").Reply(r.Id, new("x", 200, 100, false)));
        Assert.IsType<PhysicalFileResult>(await Controller(s, "Employee").GetImage(r.Id, r.ImageFiles[0]));
        Assert.IsType<ForbidResult>(await Controller(s, "Employee").Delete(r.Id)); // delete = admins only
    }

    [Fact]
    public async Task Cleanup_DeletesOldClosedRequestsWithImages()
    {
        var s = Seed();
        await Send(s, new() { Image() });
        var r = await s.Db.BookingRequests.SingleAsync();
        r.Status = "Declined";
        r.UpdatedAt = DateTime.UtcNow.AddDays(-200);
        await s.Db.SaveChangesAsync();
        var storage = new BookingRequestStorage(_root);
        var folder = storage.FolderFor(r.TenantId, r.Id);
        Assert.True(Directory.Exists(folder));

        Assert.Equal(1, await BookingRequestCleanupService.DeleteExpiredAsync(s.Db, storage, DateTime.UtcNow));
        Assert.False(Directory.Exists(folder));
        Assert.Empty(await s.Db.BookingRequests.ToListAsync());
    }
}
