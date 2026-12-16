using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

/// <summary>Thrown when a follow-up service (e.g. "Auffüllen") is booked too late or without a predecessor.</summary>
public class FollowUpViolationException : BookingRuleException
{
    public FollowUpViolationException(string message) : base("follow_up", message) { }
}

/// <summary>
/// Auffüll-Regel (Nails — IndustryFeatures.FollowUpRule): a service marked as follow-up (e.g.
/// "Auffüllen") may only be booked within Service.FollowUpMaxDays after the customer's last
/// booking of one of its predecessor services (e.g. "Neumodellage", or "Auffüllen" itself).
/// Otherwise the customer has to book the alternative (e.g. "Neumodellage").
/// </summary>
public static class FollowUpRules
{
    public const int MaxDays = 180;

    public static async Task<bool> IsAvailableAsync(GentleBookDbContext db, Guid tenantId)
    {
        var industry = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        return IndustryFeatures.AppliesTo(IndustryFeatures.FollowUpRule, industry);
    }

    public static bool IsFollowUp(Service s) => s.FollowUpMaxDays is > 0;

    /// <summary>Null when fine, otherwise a German message naming the services that qualify.</summary>
    public static async Task<string?> ValidateAsync(GentleBookDbContext db, Guid tenantId, Service service, Guid customerId, DateOnly bookingDate)
    {
        if (!IsFollowUp(service) || !await IsAvailableAsync(db, tenantId)) return null;
        var days = service.FollowUpMaxDays!.Value;
        var predecessors = (service.FollowUpOfServiceIds ?? new()).Append(service.Id).Distinct().ToList();

        var last = await db.Bookings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.TenantId == tenantId && b.CustomerId == customerId && predecessors.Contains(b.ServiceId)
                        && b.Status != BookingStatus.Cancelled && b.Status != BookingStatus.NoShow
                        && b.BookingDate < bookingDate)
            .OrderByDescending(b => b.BookingDate)
            .Select(b => (DateOnly?)b.BookingDate)
            .FirstOrDefaultAsync();
        if (last != null && bookingDate.DayNumber - last.Value.DayNumber <= days) return null;

        var names = await db.Services.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && (service.FollowUpOfServiceIds ?? new List<Guid>()).Contains(s.Id))
            .Select(s => s.Name).ToListAsync();
        var alternative = names.Count > 0 ? $" Bitte stattdessen „{string.Join("“ oder „", names)}“ buchen." : "";
        var weeks = days % 7 == 0 ? $"{days / 7} Wochen" : $"{days} Tage";
        return last == null
            ? $"„{service.Name}“ ist nur als Folgetermin buchbar (bis {weeks} nach dem letzten Termin).{alternative}"
            : $"„{service.Name}“ ist nur bis {weeks} nach dem letzten Termin möglich – der letzte war am {last:dd.MM.yyyy}.{alternative}";
    }
}
