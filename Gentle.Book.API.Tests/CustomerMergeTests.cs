using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Controllers;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Gentle.Book.API.Tests;

// "Kundenkarten zusammenführen": duplicates from before the manual-booking matching fix (and from
// typos) can be merged by the studio without losing history.
public class CustomerMergeTests
{
    private static (GentleBookDbContext db, Tenant tenant, Service service) Build()
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Professional, name: "Studio Merge");
        var service = new Service { TenantId = tenant.Id, Name = "Laser", DurationMinutes = 30, Price = 80m, IsActive = true };
        db.Services.Add(service);
        db.SaveChanges();
        return (db, tenant, service);
    }

    private static Customer C(Tenant t, string first, string last, string? email = null, string? phone = null) =>
        new() { TenantId = t.Id, FirstName = first, LastName = last, Email = email, Phone = phone };

    [Theory]
    [InlineData("+49 151 1234567", "01511234567")]
    [InlineData("0049-151-1234567", "01511234567")]
    [InlineData("0151 / 123 45 67", "01511234567")]
    [InlineData("12", null)]
    public void NormalizePhone(string input, string? expected) => Assert.Equal(expected, CustomerMergeRules.NormalizePhone(input));

    [Fact]
    public async Task FindDuplicates_GroupsByEmailPhoneAndName_StrongMatchesFirst_IgnoresDeletedAndOtherStudios()
    {
        var (db, t, _) = Build();
        var (other, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Professional, name: "Fremd");
        db.Customers.AddRange(
            C(t, "Lena", "Kunde", "lena@x.de"), C(t, "Lena", "K.", "LENA@x.de "),            // e-mail
            C(t, "Mia", "Stamm", null, "+49 151 1111111"), C(t, "Mia", "S", null, "01511111111"), // phone
            C(t, "Anna", "Müller"), C(t, "anna", " müller"),                                   // name only
            C(t, "Gelöschter", "Kunde"), C(t, "Gelöschter", "Kunde"),                          // erased — never
            C(t, "Einzel", "Kundin", "einzel@x.de"),
            C(other, "Lena", "Kunde", "lena@x.de"));                                           // other studio
        await db.SaveChangesAsync();

        var groups = await CustomerMergeRules.FindDuplicatesAsync(db, t.Id);

        Assert.Equal(3, groups.Count);
        Assert.Contains(groups, g => g.Reasons.Contains("email") && g.Customers.Count == 2);
        Assert.Contains(groups, g => g.Reasons.Contains("phone") && g.Customers.Count == 2);
        Assert.Equal(new[] { "name" }, groups[^1].Reasons); // weak match sorted last
        Assert.DoesNotContain(groups.SelectMany(g => g.Customers), c => c.FirstName == "Gelöschter" || c.FirstName == "Einzel");
    }

    [Fact]
    public async Task Merge_MovesHistory_FillsGaps_AddsCounters_AndHidesDuplicate()
    {
        var (db, t, service) = Build();
        var keep = C(t, "Lena", "Kunde", "lena@x.de"); keep.Notes = "Hauttyp II"; keep.LoyaltyPoints = 10; keep.TotalBookings = 1;
        var dup = C(t, "Lena", "Kunde", null, "0151 222"); dup.Notes = "Allergie: Latex"; dup.LoyaltyPoints = 5; dup.TotalBookings = 2;
        dup.PassToken = "pass-of-duplicate"; dup.ReferralCode = "DUPCODE1"; dup.LastVisit = new DateTime(2026, 11, 1);
        db.Customers.AddRange(keep, dup);
        var friend = C(t, "Freundin", "X", "f@x.de");
        db.Customers.Add(friend);
        db.Bookings.AddRange(
            new Booking { TenantId = t.Id, CustomerId = dup.Id, ServiceId = service.Id, Status = BookingStatus.Completed, BookingDate = new DateOnly(2026, 11, 1) },
            new Booking { TenantId = t.Id, CustomerId = dup.Id, ServiceId = service.Id, Status = BookingStatus.Confirmed, BookingDate = new DateOnly(2026, 12, 1) });
        db.TreatmentPackages.Add(new TreatmentPackage { TenantId = t.Id, CustomerId = dup.Id, ServiceId = service.Id, Name = "Laser 6x", TotalSessions = 6, BookingToken = "tok" });
        db.Vouchers.Add(new Voucher { TenantId = t.Id, CustomerId = dup.Id, Code = "STAMP1" });
        db.LoyaltyPointsTransactions.Add(new LoyaltyPointsTransaction { TenantId = t.Id, CustomerId = dup.Id, Points = 5, Reason = "Besuch" });
        db.Referrals.Add(new Referral { TenantId = t.Id, ReferrerCustomerId = dup.Id, ReferredCustomerId = friend.Id });
        await db.SaveChangesAsync();

        var r = await CustomerMergeRules.MergeAsync(db, t.Id, keep.Id, dup.Id);

        Assert.Equal((2, 1, 1, 1, 1), (r.MovedBookings, r.MovedPackages, r.MovedVouchers, r.MovedReferrals, r.MovedLoyaltyTransactions));
        Assert.Equal(2, await db.Bookings.CountAsync(b => b.CustomerId == keep.Id));
        Assert.Equal(keep.Id, (await db.TreatmentPackages.SingleAsync()).CustomerId);
        Assert.Equal(keep.Id, (await db.Referrals.SingleAsync()).ReferrerCustomerId);

        var k = await db.Customers.FindAsync(keep.Id);
        Assert.Equal("lena@x.de", k!.Email);           // own data kept
        Assert.Equal("0151 222", k.Phone);             // gap filled
        Assert.Equal("Hauttyp II\n\nAllergie: Latex", k.Notes);
        Assert.Equal((15, 3), (k.LoyaltyPoints, k.TotalBookings));
        Assert.Equal(new DateTime(2026, 11, 1), k.LastVisit);
        Assert.Equal(("pass-of-duplicate", "DUPCODE1"), (k.PassToken, k.ReferralCode)); // sent links keep working

        var d = await db.Customers.FindAsync(dup.Id);
        Assert.Equal(keep.Id, d!.MergedIntoCustomerId);
        Assert.Null(d.Email); Assert.Null(d.Phone); Assert.Null(d.Notes); Assert.Null(d.PassToken);
        Assert.Equal(3, await db.Customers.CountAsync()); // nothing deleted (keep, dup, friend) — dup only hidden …

        var ctx = new TenantContext(); ctx.Set(t.Id, "t", role: "TenantAdmin");
        var svc = new CustomerService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<CustomerService>.Instance, ctx, TestServiceFactory.CreateEmailService(db));
        var list = await svc.GetCustomersAsync(null, null, 1, 50);
        Assert.DoesNotContain(list.Items, c => c.Id == dup.Id);
        Assert.Empty(await svc.SearchCustomersAsync(null, "Zusammen"));
    }

    [Fact]
    public async Task Merge_NeverCreatesSelfReferral_OrBreaksUniqueReferredIndex()
    {
        var (db, t, _) = Build();
        var keep = C(t, "A", "A"); var dup = C(t, "A", "B"); var third = C(t, "T", "T");
        db.Customers.AddRange(keep, dup, third);
        db.Referrals.AddRange(
            new Referral { TenantId = t.Id, ReferrerCustomerId = keep.Id, ReferredCustomerId = dup.Id }, // keep invited dup
            new Referral { TenantId = t.Id, ReferrerCustomerId = third.Id, ReferredCustomerId = keep.Id });
        await db.SaveChangesAsync();

        await CustomerMergeRules.MergeAsync(db, t.Id, keep.Id, dup.Id);

        Assert.DoesNotContain(await db.Referrals.ToListAsync(), r => r.ReferrerCustomerId == r.ReferredCustomerId);
        Assert.Equal(1, await db.Referrals.CountAsync(r => r.ReferredCustomerId == keep.Id));
    }

    [Fact]
    public async Task Merge_RejectsSelf_OtherStudio_AlreadyMerged()
    {
        var (db, t, _) = Build();
        var (other, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Professional, name: "Fremd");
        var a = C(t, "A", "A"); var b = C(t, "B", "B"); var foreign = C(other, "F", "F");
        db.Customers.AddRange(a, b, foreign);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => CustomerMergeRules.MergeAsync(db, t.Id, a.Id, a.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => CustomerMergeRules.MergeAsync(db, t.Id, a.Id, foreign.Id));
        await CustomerMergeRules.MergeAsync(db, t.Id, a.Id, b.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CustomerMergeRules.MergeAsync(db, t.Id, a.Id, b.Id));
        Assert.Equal("F", (await db.Customers.IgnoreQueryFilters().SingleAsync(c => c.Id == foreign.Id)).FirstName);
    }

    [Fact]
    public async Task Endpoints_AreStudioAdminOnly()
    {
        var (db, t, _) = Build();
        var ctx = new TenantContext(); ctx.Set(t.Id, "t", role: "Employee");
        var controller = new CustomerMergeController(db, ctx, new AuditService(db, new Microsoft.AspNetCore.Http.HttpContextAccessor(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AuditService>.Instance));
        Assert.IsType<ForbidResult>(await controller.GetDuplicates());
        Assert.IsType<ForbidResult>(await controller.Merge(Guid.NewGuid(), new(Guid.NewGuid())));
    }
}
