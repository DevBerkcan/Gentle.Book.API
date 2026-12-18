using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GentleBook.Api.Services;

/// <summary>
/// Räume/Liegen (IndustryFeatures.Resources) and Partnermassage (IndustryFeatures.PartnerBooking).
/// Both are extra conditions on top of the normal employee availability: a slot is only bookable
/// when one of the service's rooms is free and — for a two-therapist service — a second eligible
/// person is free as well. Used by availability, public and manual booking and physio series.
/// </summary>
public static class ResourceRules
{
    private static async Task<IndustryType> IndustryAsync(GentleBookDbContext db, Guid tenantId) =>
        await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();

    public static async Task<bool> NeedsCheckAsync(GentleBookDbContext db, Guid tenantId, Service s)
    {
        if (s.ResourceIds.Count == 0 && s.RequiredStaff < 2) return false;
        var industry = await IndustryAsync(db, tenantId);
        return (s.ResourceIds.Count > 0 && IndustryFeatures.AppliesTo(IndustryFeatures.Resources, industry))
               || (s.RequiredStaff >= 2 && IndustryFeatures.AppliesTo(IndustryFeatures.PartnerBooking, industry));
    }

    /// <summary>(needed, free room or null). Rooms are busy for an overlapping non-cancelled booking incl. its buffer.</summary>
    public static async Task<(bool Needed, Guid? ResourceId)> FindFreeResourceAsync(GentleBookDbContext db, Guid tenantId, Service s,
        DateOnly date, TimeOnly start, TimeOnly end, Guid? excludeBookingId = null)
    {
        if (s.ResourceIds.Count == 0 || !IndustryFeatures.AppliesTo(IndustryFeatures.Resources, await IndustryAsync(db, tenantId)))
            return (false, null);
        var active = await db.Resources.IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId && r.IsActive && s.ResourceIds.Contains(r.Id))
            .OrderBy(r => r.DisplayOrder).ThenBy(r => r.Name)
            .Select(r => r.Id).ToListAsync();
        if (active.Count == 0) return (false, null); // rooms deleted/deactivated → don't block bookings
        var busy = await db.Bookings.IgnoreQueryFilters()
            .Where(b => b.TenantId == tenantId && b.BookingDate == date && b.ResourceId != null && active.Contains(b.ResourceId.Value)
                        && b.Id != excludeBookingId && b.Status != BookingStatus.Cancelled
                        && b.StartTime < end && b.EndTime.AddMinutes(b.Service.BufferTimeMinutes) > start)
            .Select(b => b.ResourceId!.Value).ToListAsync();
        var free = active.FirstOrDefault(id => !busy.Contains(id));
        return (true, free == Guid.Empty ? null : free);
    }

    private static async Task<List<Guid>> EligibleStaffAsync(GentleBookDbContext db, Guid tenantId, Service s)
    {
        var assigned = await db.ServiceEmployees.Where(se => se.ServiceId == s.Id).Select(se => se.EmployeeId).ToListAsync();
        return await db.Employees.IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId && e.IsActive && (assigned.Count == 0 || assigned.Contains(e.Id)))
            .OrderBy(e => e.Name).Select(e => e.Id).ToListAsync();
    }

    /// <summary>
    /// Partnermassage: (needed, primary, second). With a chosen primary only a second free person is
    /// searched; without one, the first two free eligible people are taken.
    /// </summary>
    public static async Task<(bool Needed, Guid? Primary, Guid? Second)> FindStaffAsync(GentleBookDbContext db, Guid tenantId, Service s,
        DateOnly date, TimeOnly start, TimeOnly end, Guid? primaryEmployeeId)
    {
        if (s.RequiredStaff < 2 || !IndustryFeatures.AppliesTo(IndustryFeatures.PartnerBooking, await IndustryAsync(db, tenantId)))
            return (false, primaryEmployeeId, null);
        var availability = new AvailabilityService(db, NullLogger<AvailabilityService>.Instance, new TenantContext());
        var free = new List<Guid>();
        foreach (var id in await EligibleStaffAsync(db, tenantId, s))
        {
            if (id == primaryEmployeeId) continue;
            if (await availability.IsTimeSlotAvailableForEmployeeAsync(date, start, end, id, tenantId)) free.Add(id);
            if (free.Count >= (primaryEmployeeId == null ? 2 : 1)) break;
        }
        return primaryEmployeeId != null
            ? (true, primaryEmployeeId, free.Count > 0 ? free[0] : null)
            : (true, free.Count > 0 ? free[0] : null, free.Count > 1 ? free[1] : null);
    }

    /// <summary>Message when a needed room / second person is missing, otherwise null.</summary>
    public static string? MissingMessage(bool resourceNeeded, Guid? resourceId, bool staffNeeded, Guid? second) =>
        resourceNeeded && resourceId == null ? "Zu dieser Zeit ist kein passender Raum mehr frei. Bitte eine andere Zeit wählen."
        : staffNeeded && second == null ? "Für die Partnermassage ist zu dieser Zeit keine zweite Therapeutin / kein zweiter Therapeut frei."
        : null;
}
