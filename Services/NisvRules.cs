// Services/NisvRules.cs
// Shared NiSV checks used by the NiSV controller AND the booking paths (public + manual), so the
// "only qualified staff may perform a NiSV treatment" rule lives in one place.
using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

public static class NisvRules
{
    public record NisvStatus(bool Enabled, bool Available, string? UnavailableReason, IndustryType Industry, SubscriptionPlan Plan);

    /// <summary>
    /// Enabled = switched on AND still allowed (Beauty + plan). Available = may be switched on.
    /// Uses IgnoreQueryFilters so it also works from anonymous public-booking requests.
    /// </summary>
    public static async Task<NisvStatus> GetStatusAsync(GentleBookDbContext db, Guid tenantId)
    {
        var row = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new
            {
                t.IndustryType,
                Plan = t.Subscription != null ? t.Subscription.Plan : SubscriptionPlan.Trial,
                Enabled = t.Settings != null && t.Settings.NisvEnabled,
            })
            .FirstOrDefaultAsync();
        if (row == null) return new NisvStatus(false, false, "Mandant nicht gefunden.", IndustryType.Other, SubscriptionPlan.Trial);

        var reason = NisvGate.ValidateAvailability(row.IndustryType, row.Plan);
        return new NisvStatus(row.Enabled && reason == null, reason == null, reason, row.IndustryType, row.Plan);
    }

    public static async Task<bool> IsEnabledAsync(GentleBookDbContext db, Guid tenantId) =>
        (await GetStatusAsync(db, tenantId)).Enabled;

    /// <summary>Employees holding a Fachkunde for the technology that is valid on the given date.</summary>
    public static async Task<HashSet<Guid>> QualifiedEmployeeIdsAsync(
        GentleBookDbContext db, Guid tenantId, NisvTechnology technology, DateOnly onDate)
    {
        var ids = await db.NisvQualifications.IgnoreQueryFilters().AsNoTracking()
            .Where(q => q.TenantId == tenantId && q.Technology == technology && q.CertifiedOn <= onDate && q.ValidUntil >= onDate)
            .Select(q => q.EmployeeId)
            .ToListAsync();
        return ids.ToHashSet();
    }

    /// <summary>
    /// Null when the booking may be created. Only applies when the module is on and the service
    /// is a NiSV treatment. A booking without a chosen employee is allowed (the studio assigns
    /// one later) — the NiSV overview lists those as "Anwender:in fehlt".
    /// </summary>
    public static async Task<string?> ValidateEmployeeForBookingAsync(
        GentleBookDbContext db, Guid tenantId, Service service, Guid? employeeId, DateOnly bookingDate)
    {
        if (service.NisvTechnology is not { } technology || employeeId is not { } empId) return null;
        if (!await IsEnabledAsync(db, tenantId)) return null;

        var qualified = await QualifiedEmployeeIdsAsync(db, tenantId, technology, bookingDate);
        return qualified.Contains(empId)
            ? null
            : $"Diese Behandlung ({NisvGate.Label(technology)}) darf nach der NiSV nur von Mitarbeitenden mit gültigem Fachkunde-Nachweis durchgeführt werden. Bitte wählen Sie eine andere Person.";
    }
}
