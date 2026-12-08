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

// Kundenpflege: "Neukunde" hint, Kundenakte notes, reminder-email consent (double opt-in,
// unsubscribe) and the rhythm-based "Kunden erinnern" list/send.
public class CustomerCareTests
{
    private sealed record Studio(string DbName, Tenant Tenant, Service Service, Customer Customer);

    private static Studio Seed(int? serviceWeeks = null, int defaultWeeks = 6, SubscriptionPlan? plan = null)
    {
        var dbName = Guid.NewGuid().ToString();
        using var db = TestDbContextFactory.Create(dbName);
        var tenant = new Tenant { Name = "Studio Rhythmus", Slug = "studio-rhythmus-" + Guid.NewGuid().ToString()[..6], IsActive = true };
        db.Tenants.Add(tenant);
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = tenant.Name, TimeZone = "Europe/Berlin", RecallDefaultWeeks = defaultWeeks });
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Gesicht" };
        db.ServiceCategories.Add(category);
        var service = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Hydrafacial", DurationMinutes = 60, Price = 120m, IsActive = true, RecallIntervalWeeks = serviceWeeks };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Lena", LastName = "Kunde", Email = $"lena-{Guid.NewGuid():N}@example.de", CreatedAt = DateTime.UtcNow.AddYears(-1) };
        db.AddRange(service, customer);
        if (plan is { } p) db.Subscriptions.Add(new Subscription { TenantId = tenant.Id, Plan = p, Status = SubscriptionStatus.Active });
        db.SaveChanges();
        return new Studio(dbName, tenant, service, customer);
    }

    private static GentleBookDbContext Db(Studio s)
    {
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, isSuperAdmin: false, role: "TenantAdmin");
        return new GentleBookDbContext(new DbContextOptionsBuilder<GentleBookDbContext>().UseInMemoryDatabase(s.DbName).Options, ctx);
    }

    private static (CustomerCareController controller, FakeBackgroundJobClient jobs) Controller(GentleBookDbContext db, Guid tenantId, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(tenantId, "t", isSuperAdmin: false, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", tenantId.ToString()),
        }, "TestAuth"));
        var http = new DefaultHttpContext { User = user };
        var audit = new AuditService(db, new HttpContextAccessor { HttpContext = http }, NullLogger<AuditService>.Instance);
        var jobs = new FakeBackgroundJobClient();
        return (new CustomerCareController(db, ctx, audit, jobs) { ControllerContext = new ControllerContext { HttpContext = http } }, jobs);
    }

    private static Booking AddBooking(GentleBookDbContext db, Studio s, DateOnly date, BookingStatus status, Guid? customerId = null, DateTime? createdAt = null)
    {
        var b = new Booking
        {
            TenantId = s.Tenant.Id, CustomerId = customerId ?? s.Customer.Id, ServiceId = s.Service.Id,
            BookingDate = date, StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 0), Status = status,
            CreatedAt = createdAt ?? DateTime.UtcNow,
        };
        db.Bookings.Add(b);
        db.SaveChanges();
        return b;
    }

    private static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")));
    private static T Body<T>(IActionResult r) where T : class => (T)((ObjectResult)r).Value!;
    private static object? Prop(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o);

    // ── Rhythmus ──────────────────────────────────────────────────

    [Fact]
    public void Compute_UsesServiceIntervalOverStudioDefault_AndMarksDue()
    {
        var serviceId = Guid.NewGuid();
        var services = new Dictionary<Guid, (string, int?)> { [serviceId] = ("Hydrafacial", 4) };
        var today = new DateOnly(2026, 12, 8);
        var rows = new[] { new CustomerMarketingRules.VisitRow(Guid.Empty, serviceId, today.AddDays(-30), new TimeOnly(10, 0), BookingStatus.Completed) };

        var info = CustomerMarketingRules.Compute(rows, services, defaultWeeks: 8, lastRecallSentAt: null, today, new TimeOnly(9, 0));

        Assert.Equal(4, info.IntervalWeeks);
        Assert.Equal(today.AddDays(-2), info.DueOn);
        Assert.Equal("Due", info.Status);
    }

    [Fact]
    public void Compute_UpcomingBookingOrAlreadyRemindedIsNotDue_NoCompletedVisitIsNoVisit()
    {
        var serviceId = Guid.NewGuid();
        var services = new Dictionary<Guid, (string, int?)> { [serviceId] = ("Facial", null) };
        var today = new DateOnly(2026, 12, 8);
        var done = new CustomerMarketingRules.VisitRow(Guid.Empty, serviceId, today.AddDays(-100), new TimeOnly(10, 0), BookingStatus.Completed);
        var future = new CustomerMarketingRules.VisitRow(Guid.Empty, serviceId, today.AddDays(3), new TimeOnly(10, 0), BookingStatus.Confirmed);
        var cancelled = new CustomerMarketingRules.VisitRow(Guid.Empty, serviceId, today.AddDays(-5), new TimeOnly(10, 0), BookingStatus.Cancelled);

        Assert.Equal("Upcoming", CustomerMarketingRules.Compute(new[] { done, future }, services, 6, null, today, new TimeOnly(9, 0)).Status);
        Assert.Equal("Reminded", CustomerMarketingRules.Compute(new[] { done }, services, 6, DateTime.UtcNow.AddDays(-1), today, new TimeOnly(9, 0)).Status);
        Assert.Equal("NotYet", CustomerMarketingRules.Compute(new[] { done }, services, 52, null, today, new TimeOnly(9, 0)).Status);
        Assert.Equal("NoVisit", CustomerMarketingRules.Compute(new[] { cancelled }, services, 6, null, today, new TimeOnly(9, 0)).Status);
    }

    // ── Einwilligung ──────────────────────────────────────────────

    [Fact]
    public void Consent_DoubleOptIn_Lifecycle()
    {
        var c = new Customer { Email = "a@example.de" };
        var now = DateTime.UtcNow;

        Assert.True(CustomerMarketingRules.RequestOnlineConsent(c, now));
        Assert.Equal("Pending", CustomerMarketingRules.ConsentState(c));
        Assert.False(CustomerMarketingRules.IsMailable(c)); // ticking the box alone is not enough
        Assert.False(CustomerMarketingRules.RequestOnlineConsent(c, now.AddMinutes(5))); // no second mail while pending

        CustomerMarketingRules.Confirm(c, CustomerMarketingRules.SourceOnline, now.AddMinutes(10));
        Assert.True(CustomerMarketingRules.IsMailable(c));
        Assert.False(CustomerMarketingRules.RequestOnlineConsent(c, now.AddMinutes(20)));

        CustomerMarketingRules.OptOut(c, now.AddDays(1));
        Assert.Equal("OptedOut", CustomerMarketingRules.ConsentState(c));
        Assert.False(CustomerMarketingRules.IsMailable(c));

        Assert.True(CustomerMarketingRules.RequestOnlineConsent(c, now.AddDays(2))); // ticks it again at a new booking
        Assert.Equal("Pending", CustomerMarketingRules.ConsentState(c));
    }

    [Fact]
    public void Consent_WithoutEmail_IsNeverRequested()
    {
        var c = new Customer { Email = null };
        Assert.False(CustomerMarketingRules.RequestOnlineConsent(c, DateTime.UtcNow));
        Assert.Equal("None", CustomerMarketingRules.ConsentState(c));
    }

    [Fact]
    public async Task PublicConfirm_OnlyConfirmsPending_AndOldLinkCannotResubscribeAfterOptOut()
    {
        var s = Seed();
        using var db = Db(s);
        var customer = await db.Customers.FirstAsync(c => c.Id == s.Customer.Id);
        CustomerMarketingRules.RequestOnlineConsent(customer, DateTime.UtcNow);
        await db.SaveChangesAsync();
        var token = customer.MarketingToken!;
        var controller = new PublicController(db);

        Assert.IsType<OkObjectResult>(await controller.ConfirmEmailPreferences(new PublicController.EmailPreferenceTokenDto(token)));
        Assert.NotNull((await db.Customers.AsNoTracking().FirstAsync(c => c.Id == customer.Id)).MarketingConsentAt);

        Assert.IsType<OkObjectResult>(await controller.UnsubscribeEmailPreferences(new PublicController.EmailPreferenceTokenDto(token)));
        var after = await db.Customers.AsNoTracking().FirstAsync(c => c.Id == customer.Id);
        Assert.Null(after.MarketingConsentAt);
        Assert.NotNull(after.MarketingOptOutAt);

        Assert.IsType<ConflictObjectResult>(await controller.ConfirmEmailPreferences(new PublicController.EmailPreferenceTokenDto(token)));
        Assert.IsType<NotFoundObjectResult>(await controller.ConfirmEmailPreferences(new PublicController.EmailPreferenceTokenDto("unknown")));
    }

    // ── Kunden erinnern ───────────────────────────────────────────

    [Fact]
    public async Task SendRecall_OnlyQueuesCustomersWithConsent_AndNotTwiceWithinAWeek()
    {
        var s = Seed();
        using var db = Db(s);
        var withConsent = await db.Customers.FirstAsync(c => c.Id == s.Customer.Id);
        CustomerMarketingRules.Confirm(withConsent, CustomerMarketingRules.SourceStudio, DateTime.UtcNow);
        var pending = new Customer { TenantId = s.Tenant.Id, FirstName = "Pia", LastName = "Pending", Email = "pia@example.de" };
        CustomerMarketingRules.RequestOnlineConsent(pending, DateTime.UtcNow);
        db.Customers.Add(pending);
        await db.SaveChangesAsync();

        var (controller, jobs) = Controller(db, s.Tenant.Id);
        var result = await controller.SendRecall(new CustomerCareController.SendRecallDto(new() { withConsent.Id, pending.Id }));
        var body = ((OkObjectResult)result).Value!;
        Assert.Equal(1, Prop(body, "queued"));
        Assert.Equal(1, Prop(body, "skippedNoConsent"));
        Assert.Single(jobs.CreatedJobs);
        Assert.NotNull((await db.Customers.AsNoTracking().FirstAsync(c => c.Id == withConsent.Id)).LastRecallSentAt);

        var again = ((OkObjectResult)await controller.SendRecall(new CustomerCareController.SendRecallDto(new() { withConsent.Id }))).Value!;
        Assert.Equal(0, Prop(again, "queued"));
        Assert.Equal(1, Prop(again, "skippedRecentlyReminded"));
        Assert.Single(jobs.CreatedJobs);
    }

    [Fact]
    public async Task RecallList_ShowsDueCustomer_WithServiceRhythm()
    {
        var s = Seed(serviceWeeks: 4);
        using var db = Db(s);
        AddBooking(db, s, Today.AddDays(-40), BookingStatus.Completed);

        var (controller, _) = Controller(db, s.Tenant.Id);
        var body = ((OkObjectResult)await controller.GetRecallList("due", null)).Value!;
        Assert.Equal(1, Prop(body, "totalCount"));
        var item = ((System.Collections.IEnumerable)Prop(body, "items")!).Cast<object>().Single();
        Assert.Equal(4, Prop(item, "intervalWeeks"));
        Assert.Equal("Due", Prop(item, "status"));
        Assert.Equal(12, Prop(item, "overdueDays"));
    }

    [Fact]
    public async Task Endpoints_AreAdminOnly()
    {
        var s = Seed();
        using var db = Db(s);
        var (controller, _) = Controller(db, s.Tenant.Id, role: "Employee");
        Assert.IsType<ForbidResult>(await controller.GetRecallList(null, null));
        Assert.IsType<ForbidResult>(await controller.SendRecall(new CustomerCareController.SendRecallDto(new() { s.Customer.Id })));
        Assert.IsType<ForbidResult>(await controller.GetRecord(s.Customer.Id));
    }

    [Fact]
    public async Task StudioConsent_RequiresEmail()
    {
        var s = Seed();
        using var db = Db(s);
        var noMail = new Customer { TenantId = s.Tenant.Id, FirstName = "Ohne", LastName = "Mail" };
        db.Customers.Add(noMail);
        await db.SaveChangesAsync();
        var (controller, _) = Controller(db, s.Tenant.Id);

        Assert.IsType<BadRequestObjectResult>(await controller.SetMarketingConsent(noMail.Id, new CustomerCareController.SetMarketingConsentDto(true)));
        Assert.IsType<OkObjectResult>(await controller.SetMarketingConsent(s.Customer.Id, new CustomerCareController.SetMarketingConsentDto(true)));
        var c = await db.Customers.AsNoTracking().FirstAsync(x => x.Id == s.Customer.Id);
        Assert.Equal(CustomerMarketingRules.SourceStudio, c.MarketingConsentSource);
    }

    // ── Neukunde / Akte ───────────────────────────────────────────

    [Fact]
    public async Task History_NewCustomerCreatedWithBooking_VsKnownCustomer()
    {
        var s = Seed();
        using var db = Db(s);
        var newcomer = new Customer { TenantId = s.Tenant.Id, FirstName = "Neu", LastName = "Kundin", Email = "neu@example.de", CreatedAt = DateTime.UtcNow };
        db.Customers.Add(newcomer);
        await db.SaveChangesAsync();
        var newBooking = AddBooking(db, s, Today.AddDays(5), BookingStatus.Confirmed, newcomer.Id);

        AddBooking(db, s, Today.AddDays(-30), BookingStatus.Completed, createdAt: DateTime.UtcNow.AddDays(-35));
        var knownBooking = AddBooking(db, s, Today.AddDays(5), BookingStatus.Confirmed);

        var history = await CustomerMarketingRules.HistoryForBookingsAsync(db, new[]
        {
            (newBooking.Id, newcomer.Id, newBooking.BookingDate, newBooking.StartTime, newBooking.CreatedAt),
            (knownBooking.Id, s.Customer.Id, knownBooking.BookingDate, knownBooking.StartTime, knownBooking.CreatedAt),
        });

        Assert.True(history[newBooking.Id].IsNewCustomer);
        Assert.False(history[knownBooking.Id].IsNewCustomer);
        Assert.Equal(1, history[knownBooking.Id].PreviousVisits);
    }

    [Fact]
    public async Task StatusChangeWithoutNote_KeepsTreatmentNote()
    {
        var s = Seed();
        using var db = Db(s);
        var booking = AddBooking(db, s, Today.AddDays(-1), BookingStatus.Confirmed);
        var (controller, _) = Controller(db, s.Tenant.Id);
        Assert.IsType<OkObjectResult>(await controller.UpdateTreatmentNote(s.Customer.Id, booking.Id,
            new CustomerCareController.UpdateTreatmentNoteDto("Haut leicht gerötet, nächstes Mal sanfteres Peeling")));

        var admin = new AdminService(db, NullLogger<AdminService>.Instance, TestServiceFactory.CreateEmailService(db),
            new LoyaltyService(db, NullLogger<LoyaltyService>.Instance), TestServiceFactory.CreateVoucherService(db), new FakeBackgroundJobClient(), new TenantContext());
        await admin.UpdateBookingStatusAsync(booking.Id, new UpdateBookingStatusDto("Completed", null));

        Assert.Equal("Haut leicht gerötet, nächstes Mal sanfteres Peeling",
            (await db.Bookings.AsNoTracking().FirstAsync(b => b.Id == booking.Id)).AdminNotes);
    }

    [Fact]
    public async Task TreatmentNote_OtherStudiosBooking_IsNotFound()
    {
        var a = Seed();
        var b = Seed();
        Guid foreignBookingId;
        using (var dbB = Db(b)) foreignBookingId = AddBooking(dbB, b, Today, BookingStatus.Confirmed).Id;

        using var db = Db(a);
        var (controller, _) = Controller(db, a.Tenant.Id);
        Assert.IsType<NotFoundObjectResult>(await controller.UpdateTreatmentNote(b.Customer.Id, foreignBookingId,
            new CustomerCareController.UpdateTreatmentNoteDto("x")));
    }

    [Fact]
    public async Task Erasure_ClearsTreatmentNotesAndReminderConsent()
    {
        var s = Seed();
        using var db = Db(s);
        var booking = AddBooking(db, s, Today.AddDays(-1), BookingStatus.Completed);
        booking.AdminNotes = "Allergie gegen Duftstoffe";
        var customer = await db.Customers.FirstAsync(c => c.Id == s.Customer.Id);
        CustomerMarketingRules.Confirm(customer, CustomerMarketingRules.SourceStudio, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, isSuperAdmin: false, role: "TenantAdmin");
        var svc = new CustomerService(db, NullLogger<CustomerService>.Instance, ctx, TestServiceFactory.CreateEmailService(db));
        await svc.DeleteCustomerAsync(s.Customer.Id, null, isAdmin: true);

        Assert.Null((await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == booking.Id)).AdminNotes);
        var c = await db.Customers.AsNoTracking().FirstAsync(x => x.Id == s.Customer.Id);
        Assert.Null(c.MarketingConsentAt);
        Assert.Null(c.MarketingToken);
    }

    // ── Plan: "Kunden erinnern" erst ab Pro ───────────────────────

    [Theory]
    [InlineData(SubscriptionPlan.Starter, false)]
    [InlineData(SubscriptionPlan.Trial, true)]
    [InlineData(SubscriptionPlan.Professional, true)]
    [InlineData(SubscriptionPlan.Agency, true)]
    public void RecallGate_ProAgencyAndTrialOnly(SubscriptionPlan plan, bool allowed) =>
        Assert.Equal(allowed, GentleBook.Api.Configuration.RecallGate.IsAllowed(plan));

    [Fact]
    public async Task Starter_RecallEndpointsReturn402_ButKundenakteStillWorks()
    {
        var s = Seed(plan: SubscriptionPlan.Starter);
        using var db = Db(s);
        var (controller, jobs) = Controller(db, s.Tenant.Id);

        Assert.Equal(402, ((ObjectResult)await controller.GetRecallList(null, null)).StatusCode);
        Assert.Equal(402, ((ObjectResult)await controller.SendRecall(new CustomerCareController.SendRecallDto(new() { s.Customer.Id }))).StatusCode);
        Assert.Equal(402, ((ObjectResult)await controller.GetRecallSettings()).StatusCode);
        Assert.Equal(402, ((ObjectResult)await controller.SetMarketingConsent(s.Customer.Id, new CustomerCareController.SetMarketingConsentDto(true))).StatusCode);
        Assert.Empty(jobs.CreatedJobs);

        var record = await controller.GetRecord(s.Customer.Id);
        Assert.IsType<OkObjectResult>(record);
        Assert.Equal(false, Prop(((OkObjectResult)record).Value!, "remindersAvailable"));
        var booking = AddBooking(db, s, Today.AddDays(-1), BookingStatus.Completed);
        Assert.IsType<OkObjectResult>(await controller.UpdateTreatmentNote(s.Customer.Id, booking.Id, new CustomerCareController.UpdateTreatmentNoteDto("Notiz")));
    }

    // ── Automatischer Versand ─────────────────────────────────────

    private static Customer AddConsentedCustomer(GentleBookDbContext db, Studio s, string name)
    {
        var c = new Customer { TenantId = s.Tenant.Id, FirstName = name, LastName = "Kundin", Email = $"{name.ToLower()}-{Guid.NewGuid():N}@example.de" };
        CustomerMarketingRules.Confirm(c, CustomerMarketingRules.SourceStudio, DateTime.UtcNow.AddMonths(-6));
        db.Customers.Add(c);
        db.SaveChanges();
        return c;
    }

    [Fact]
    public async Task AutoSend_RemindsDueCustomersWithConsent_OncePerVisit()
    {
        var s = Seed(serviceWeeks: 4, plan: SubscriptionPlan.Professional);
        using var db = Db(s);
        var due = AddConsentedCustomer(db, s, "Fällig");
        AddBooking(db, s, Today.AddDays(-35), BookingStatus.Completed, due.Id);              // due 7 days ago
        var longGone = AddConsentedCustomer(db, s, "Lange");
        AddBooking(db, s, Today.AddDays(-28 - 90), BookingStatus.Completed, longGone.Id);    // overdue 90 days > 60
        var notYet = AddConsentedCustomer(db, s, "Bald");
        AddBooking(db, s, Today.AddDays(-10), BookingStatus.Completed, notYet.Id);
        AddBooking(db, s, Today.AddDays(-35), BookingStatus.Completed);                      // s.Customer: due, but no consent

        var jobs = new FakeBackgroundJobClient();
        var (today, now) = CustomerMarketingRules.StudioNow();
        Assert.Equal(1, await RecallAutoSendService.RunForTenantAsync(db, jobs, s.Tenant.Id, today, now));
        Assert.Single(jobs.CreatedJobs);
        Assert.NotNull((await db.Customers.AsNoTracking().FirstAsync(c => c.Id == due.Id)).LastRecallSentAt);

        // Next morning: already reminded for this visit → nothing again.
        Assert.Equal(0, await RecallAutoSendService.RunForTenantAsync(db, jobs, s.Tenant.Id, today.AddDays(1), now));
        Assert.Single(jobs.CreatedJobs);
    }

    [Fact]
    public async Task AutoSend_SkipsStarterPlan()
    {
        var s = Seed(serviceWeeks: 4, plan: SubscriptionPlan.Starter);
        using var db = Db(s);
        var due = AddConsentedCustomer(db, s, "Fällig");
        AddBooking(db, s, Today.AddDays(-35), BookingStatus.Completed, due.Id);

        var jobs = new FakeBackgroundJobClient();
        var (today, now) = CustomerMarketingRules.StudioNow();
        Assert.Equal(0, await RecallAutoSendService.RunForTenantAsync(db, jobs, s.Tenant.Id, today, now));
        Assert.Empty(jobs.CreatedJobs);
    }

    [Fact]
    public async Task Settings_AutoSendCanBeSwitched()
    {
        var s = Seed(plan: SubscriptionPlan.Professional);
        using var db = Db(s);
        var (controller, _) = Controller(db, s.Tenant.Id);
        Assert.IsType<OkObjectResult>(await controller.UpdateRecallSettings(new CustomerCareController.UpdateRecallSettingsDto(6, null, true)));
        Assert.True((await db.TenantSettings.AsNoTracking().FirstAsync(x => x.TenantId == s.Tenant.Id)).RecallAutoSend);
        // Older clients that don't send the flag leave it unchanged.
        Assert.IsType<OkObjectResult>(await controller.UpdateRecallSettings(new CustomerCareController.UpdateRecallSettingsDto(8, null)));
        Assert.True((await db.TenantSettings.AsNoTracking().FirstAsync(x => x.TenantId == s.Tenant.Id)).RecallAutoSend);
    }
}
