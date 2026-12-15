using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

/// <summary>Thrown when a booking breaks a service's minimum interval; admins may override it (manual booking).</summary>
public class MinIntervalViolationException : InvalidOperationException
{
    public MinIntervalViolationException(string message) : base(message) { }
}

/// <summary>
/// Mindestabstand zwischen Behandlungen (Beauty — IndustryFeatures.MinInterval): e.g. laser at
/// the earliest every 28 days. A customer's booking of a service must be at least
/// Service.MinIntervalDays away from her other (non-cancelled, non-no-show) bookings of the same
/// service — before AND after, so an early re-booking can't slip in front of an existing one.
/// </summary>
public static class MinIntervalRules
{
    public const int MaxDays = 365;

    public static async Task<bool> IsAvailableAsync(GentleBookDbContext db, Guid tenantId)
    {
        var industry = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        return IndustryFeatures.AppliesTo(IndustryFeatures.MinInterval, industry);
    }

    /// <summary>Null when fine, otherwise a German message (with the earliest possible date where that helps).</summary>
    public static async Task<string?> ValidateAsync(GentleBookDbContext db, Guid tenantId, Service service, Guid customerId,
        DateOnly bookingDate, Guid? excludeBookingId = null)
    {
        if (service.MinIntervalDays is not > 0 || !await IsAvailableAsync(db, tenantId)) return null;
        var days = service.MinIntervalDays.Value;

        var others = await db.Bookings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.TenantId == tenantId && b.CustomerId == customerId && b.ServiceId == service.Id
                        && b.Id != excludeBookingId
                        && b.Status != BookingStatus.Cancelled && b.Status != BookingStatus.NoShow
                        && b.BookingDate > bookingDate.AddDays(-days) && b.BookingDate < bookingDate.AddDays(days))
            .Select(b => b.BookingDate)
            .ToListAsync();
        if (others.Count == 0) return null;

        var rule = $"Für „{service.Name}“ müssen zwischen zwei Terminen mindestens {days} Tage liegen.";
        var earlier = others.Where(d => d <= bookingDate).DefaultIfEmpty().Max();
        var later = others.Where(d => d > bookingDate).DefaultIfEmpty().Min();

        if (earlier != default && later == default)
            return $"{rule} Der letzte Termin ist am {earlier:dd.MM.yyyy} – frühestens möglich ab {earlier.AddDays(days):dd.MM.yyyy}.";
        var clash = later != default ? later : earlier;
        return $"{rule} Es gibt bereits einen Termin am {clash:dd.MM.yyyy}.";
    }
}
