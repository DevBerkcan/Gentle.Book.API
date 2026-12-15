using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

/// <summary>
/// Preis & Dauer nach Haarlänge (Friseur — IndustryFeatures.HairLengthPricing). A service with
/// HairLengthPricing has a price/duration per length; "Short" is the service's normal values.
/// One place decides duration and price for availability, public and manual bookings.
/// </summary>
public static class HairLengthRules
{
    public const string Short = "Short";
    public const string Medium = "Medium";
    public const string Long = "Long";
    public static readonly string[] All = { Short, Medium, Long };

    public static string Label(string key) => key switch
    {
        Short => "Kurz",
        Medium => "Mittel",
        Long => "Lang",
        _ => key,
    };

    public static async Task<bool> IsAvailableAsync(GentleBookDbContext db, Guid tenantId)
    {
        var industry = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        return IndustryFeatures.AppliesTo(IndustryFeatures.HairLengthPricing, industry);
    }

    public static string? Normalize(string? key) =>
        All.FirstOrDefault(k => string.Equals(k, key?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Duration and price for a length; the normal values when the service has no length pricing.</summary>
    public static (int DurationMinutes, decimal Price) Resolve(Service s, string? length)
    {
        if (!s.HairLengthPricing) return (s.DurationMinutes, s.Price);
        return Normalize(length) switch
        {
            Medium => (s.DurationMedium ?? s.DurationMinutes, s.PriceMedium ?? s.Price),
            Long => (s.DurationLong ?? s.DurationMedium ?? s.DurationMinutes, s.PriceLong ?? s.PriceMedium ?? s.Price),
            _ => (s.DurationMinutes, s.Price),
        };
    }

    /// <summary>
    /// Validated length for a booking: null when the studio/service doesn't use length pricing;
    /// an error when the service does but no valid length was chosen.
    /// </summary>
    public static async Task<(string? Length, string? Error)> ForBookingAsync(GentleBookDbContext db, Guid tenantId, Service s, string? requested)
    {
        if (!s.HairLengthPricing || !await IsAvailableAsync(db, tenantId)) return (null, null);
        var length = Normalize(requested);
        return length == null ? (null, "Bitte die Haarlänge auswählen.") : (length, null);
    }

    public static IEnumerable<object> Options(Service s) => All.Select(k =>
    {
        var (duration, price) = Resolve(s, k);
        return new { key = k, label = Label(k), durationMinutes = duration, price };
    });
}
