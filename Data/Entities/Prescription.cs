namespace GentleBook.Api.Data.Entities;

/// <summary>
/// Verordnung (Physiotherapie): a prescription for a number of treatment units, e.g. "6× KG,
/// 1–2× pro Woche". Appointments are linked via Booking.PrescriptionId; used units = linked
/// bookings that are not cancelled / no-show. Physio only (IndustryFeatures.Prescriptions).
/// Kept on customer erasure (part of the practice's treatment documentation); removed with the tenant.
/// </summary>
public class Prescription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;

    public DateOnly IssuedOn { get; set; }
    /// <summary>Spätester Behandlungsbeginn (gesetzlich in der Regel 28 Tage nach Ausstellung).</summary>
    public DateOnly? StartBy { get; set; }
    public string? Physician { get; set; }
    /// <summary>Heilmittel, e.g. "KG", "MT", "Manuelle Lymphdrainage".</summary>
    public string Remedy { get; set; } = string.Empty;
    /// <summary>Service used to book the appointments (duration, price).</summary>
    public Guid? ServiceId { get; set; }
    public int Units { get; set; }
    /// <summary>e.g. "1–2× pro Woche".</summary>
    public string? Frequency { get; set; }
    /// <summary>"Kasse" | "Privat" | "BG" | "Selbstzahler".</summary>
    public string PayerType { get; set; } = "Kasse";
    public string? Notes { get; set; }
    public DateTime? ClosedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
