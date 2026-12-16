namespace GentleBook.Api.Data.Entities;

/// <summary>
/// Walk-in-Warteschlange (Barbershop — IndustryFeatures.WalkIn): a customer who comes without an
/// appointment puts themselves on today's list (online or on the shop tablet) and follows their
/// position via a ticket link (Token). The shop calls them up from the admin page.
/// </summary>
public class WalkInEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public Guid? ServiceId { get; set; }
    /// <summary>Preferred barber; null = whoever is free.</summary>
    public Guid? EmployeeId { get; set; }
    /// <summary>Secret for the customer's ticket page (/walk-in/{token}).</summary>
    public string Token { get; set; } = string.Empty;
    /// <summary>"Waiting" | "Called" | "Done" | "Left"</summary>
    public string Status { get; set; } = "Waiting";
    /// <summary>"Online" | "Laden"</summary>
    public string Source { get; set; } = "Online";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CalledAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}
