namespace GentleBook.Api.Data.Entities;

/// <summary>
/// Anfrage statt Direktbuchung (Tattoo — IndustryFeatures.TattooRequests): the customer describes
/// the motif (text, placement, size, style, reference images) and the studio answers with a price
/// range and a booking link. Reference images are stored privately (ContentRoot/uploads/private/…,
/// never under wwwroot) and only served to logged-in staff. Old closed requests are deleted
/// automatically (BookingRequestCleanupService).
/// </summary>
public class BookingRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? Placement { get; set; }
    public string? Size { get; set; }
    public string? Style { get; set; }
    public Guid? PreferredEmployeeId { get; set; }
    /// <summary>Stored file names of the reference images (inside the request's private folder).</summary>
    public List<string> ImageFiles { get; set; } = new();
    /// <summary>"New" | "Answered" | "Accepted" | "Declined" | "Archived"</summary>
    public string Status { get; set; } = "New";
    public string? Reply { get; set; }
    public decimal? PriceFrom { get; set; }
    public decimal? PriceTo { get; set; }
    public DateTime? AgeConfirmedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? AnsweredAt { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
