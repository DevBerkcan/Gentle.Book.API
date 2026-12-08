using System.Security.Cryptography;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

/// <summary>
/// Consent for reminder ("Zeit für Ihren nächsten Termin") emails and the per-customer rhythm.
///
/// Legal frame (DE): advertising by email needs prior express consent (§ 7 Abs. 2 Nr. 2 UWG),
/// which the sender must be able to prove — hence double opt-in for online consent: ticking the
/// box at booking only sets MarketingConsentRequestedAt; consent counts once the link in the
/// confirmation email is clicked. A studio may also record consent it obtained itself (signed
/// form at the desk). Every reminder carries an unsubscribe link; opting out clears consent.
/// </summary>
public static class CustomerMarketingRules
{
    public const string SourceOnline = "Online-Buchung (Double-Opt-In bestätigt)";
    public const string SourceStudio = "Im Studio erfasst";
    public const int MaxRecipientsPerSend = 200;
    public const int MinIntervalWeeks = 1;
    public const int MaxIntervalWeeks = 104;

    public static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool IsMailable(Customer c) =>
        !string.IsNullOrWhiteSpace(c.Email) && c.MarketingConsentAt != null && c.MergedIntoCustomerId == null;

    /// <summary>"Confirmed" | "Pending" | "OptedOut" | "None"</summary>
    public static string ConsentState(Customer c)
    {
        if (c.MarketingConsentAt != null) return "Confirmed";
        if (c.MarketingOptOutAt != null && (c.MarketingConsentRequestedAt == null || c.MarketingOptOutAt >= c.MarketingConsentRequestedAt))
            return "OptedOut";
        if (c.MarketingConsentRequestedAt != null) return "Pending";
        return "None";
    }

    /// <summary>Checkbox ticked online. Returns true when a confirmation email must be sent.</summary>
    public static bool RequestOnlineConsent(Customer c, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(c.Email) || c.MarketingConsentAt != null) return false;
        // Don't send another confirmation mail on every booking while one is still pending.
        if (c.MarketingConsentRequestedAt is { } requested && requested > nowUtc.AddDays(-7)
            && (c.MarketingOptOutAt == null || c.MarketingOptOutAt < requested))
            return false;
        c.MarketingConsentRequestedAt = nowUtc;
        c.MarketingToken ??= NewToken();
        return true;
    }

    public static void Confirm(Customer c, string source, DateTime nowUtc)
    {
        c.MarketingConsentAt = nowUtc;
        c.MarketingConsentSource = source;
        c.MarketingOptOutAt = null;
        c.MarketingToken ??= NewToken();
        c.UpdatedAt = nowUtc;
    }

    public static void OptOut(Customer c, DateTime nowUtc)
    {
        c.MarketingConsentAt = null;
        c.MarketingConsentSource = null;
        c.MarketingConsentRequestedAt = null;
        c.MarketingOptOutAt = nowUtc;
        c.UpdatedAt = nowUtc;
    }

    public static void ClearForErasure(Customer c)
    {
        c.MarketingConsentAt = null;
        c.MarketingConsentSource = null;
        c.MarketingConsentRequestedAt = null;
        c.MarketingToken = null;
        c.LastRecallSentAt = null;
    }

    // ── Rhythmus ──────────────────────────────────────────────────

    public sealed record RecallInfo(
        DateTime? LastVisit,
        Guid? LastServiceId,
        string? LastServiceName,
        int IntervalWeeks,
        DateOnly? DueOn,
        bool HasUpcomingBooking,
        /// <summary>"NoVisit" | "Upcoming" | "NotYet" | "Due" | "Reminded"</summary>
        string Status);

    public sealed record VisitRow(Guid CustomerId, Guid ServiceId, DateOnly Date, TimeOnly Start, BookingStatus Status);

    public static RecallInfo Compute(
        IEnumerable<VisitRow> bookingsOfCustomer,
        IReadOnlyDictionary<Guid, (string Name, int? Weeks)> services,
        int defaultWeeks,
        DateTime? lastRecallSentAt,
        DateOnly today,
        TimeOnly nowTime)
    {
        var list = bookingsOfCustomer as IList<VisitRow> ?? bookingsOfCustomer.ToList();
        var last = list
            .Where(b => b.Status == BookingStatus.Completed)
            .OrderByDescending(b => b.Date).ThenByDescending(b => b.Start)
            .FirstOrDefault();
        var hasUpcoming = list.Any(b =>
            (b.Status == BookingStatus.Pending || b.Status == BookingStatus.Confirmed)
            && (b.Date > today || (b.Date == today && b.Start >= nowTime)));

        if (last == null)
            return new RecallInfo(null, null, null, defaultWeeks, null, hasUpcoming, hasUpcoming ? "Upcoming" : "NoVisit");

        services.TryGetValue(last.ServiceId, out var svc);
        var weeks = svc.Weeks is > 0 ? svc.Weeks.Value : defaultWeeks;
        var lastVisit = last.Date.ToDateTime(last.Start);
        var dueOn = last.Date.AddDays(weeks * 7);

        string status;
        if (hasUpcoming) status = "Upcoming";
        else if (lastRecallSentAt != null && lastRecallSentAt >= lastVisit) status = "Reminded";
        else if (dueOn <= today) status = "Due";
        else status = "NotYet";

        return new RecallInfo(lastVisit, last.ServiceId, svc.Name, weeks, dueOn, hasUpcoming, status);
    }

    /// <summary>Studio-local "today/now" (all studios are in Germany, Europe/Berlin).</summary>
    public static (DateOnly today, TimeOnly now) StudioNow()
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
        return (DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
    }

    /// <summary>Rhythm status for the given customers of one studio (used by the admin list and the daily auto-send).</summary>
    public static async Task<Dictionary<Guid, RecallInfo>> ComputeForCustomersAsync(
        GentleBookDbContext db, Guid tenantId, IReadOnlyCollection<Customer> customers, DateOnly today, TimeOnly now)
    {
        var ids = customers.Select(c => c.Id).ToList();
        var rows = await db.Bookings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.TenantId == tenantId && ids.Contains(b.CustomerId))
            .Select(b => new VisitRow(b.CustomerId, b.ServiceId, b.BookingDate, b.StartTime, b.Status))
            .ToListAsync();
        var services = await db.Services.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .Select(s => new { s.Id, s.Name, s.RecallIntervalWeeks })
            .ToDictionaryAsync(s => s.Id, s => (s.Name, s.RecallIntervalWeeks));
        var defaultWeeks = await db.TenantSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId).Select(s => (int?)s.RecallDefaultWeeks).FirstOrDefaultAsync() ?? 6;

        var byCustomer = rows.ToLookup(r => r.CustomerId);
        return customers.ToDictionary(c => c.Id, c => Compute(byCustomer[c.Id], services, defaultWeeks, c.LastRecallSentAt, today, now));
    }

    public sealed record CustomerHistory(bool IsNewCustomer, int PreviousVisits);

    /// <summary>
    /// For the admin's "Neukunde / bekannt" hint on each booking:
    /// IsNewCustomer = the customer record did not exist before this booking (created together with
    /// it, no earlier booking). PreviousVisits = completed visits strictly before this appointment.
    /// </summary>
    public static async Task<Dictionary<Guid, CustomerHistory>> HistoryForBookingsAsync(
        GentleBookDbContext db, IReadOnlyCollection<(Guid BookingId, Guid CustomerId, DateOnly Date, TimeOnly Start, DateTime CreatedAt)> bookings)
    {
        var result = new Dictionary<Guid, CustomerHistory>();
        if (bookings.Count == 0) return result;
        var customerIds = bookings.Select(b => b.CustomerId).Distinct().ToList();
        var all = await db.Bookings
            .Where(b => customerIds.Contains(b.CustomerId))
            .Select(b => new { b.Id, b.CustomerId, b.BookingDate, b.StartTime, b.Status, b.CreatedAt })
            .ToListAsync();
        var customerCreated = await db.Customers
            .Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.CreatedAt })
            .ToDictionaryAsync(c => c.Id, c => c.CreatedAt);
        var byCustomer = all.GroupBy(c => c.CustomerId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var b in bookings)
        {
            var rows = byCustomer.TryGetValue(b.CustomerId, out var r) ? r : new();
            var at = b.Date.ToDateTime(b.Start);
            var previousVisits = rows.Count(x => x.Id != b.BookingId && x.Status == BookingStatus.Completed
                                                 && x.BookingDate.ToDateTime(x.StartTime) < at);
            var hadEarlierBooking = rows.Any(x => x.Id != b.BookingId && x.CreatedAt < b.CreatedAt);
            var createdWithBooking = customerCreated.TryGetValue(b.CustomerId, out var cc) && cc >= b.CreatedAt.AddMinutes(-5);
            result[b.BookingId] = new CustomerHistory(createdWithBooking && !hadEarlierBooking && previousVisits == 0, previousVisits);
        }
        return result;
    }
}
