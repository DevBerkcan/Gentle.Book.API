// Data/Entities/Booking.cs
namespace GentleBook.Api.Data.Entities;

public class Booking
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid ServiceId { get; set; }
    public Guid? EmployeeId { get; set; }
    public Guid? LocationId { get; set; }

    // Termin-Details
    public DateOnly BookingDate { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }

    // Status
    public BookingStatus Status { get; set; } = BookingStatus.Pending;

    // Kommunikation
    public DateTime? ConfirmationSentAt { get; set; }
    public DateTime? ReminderSentAt { get; set; }
    public DateTime? ReviewRequestSentAt { get; set; }
    public DateTime? IntakeFormReminderSentAt { get; set; }

    // Notizen
    public string? CustomerNotes { get; set; }
    public string? AdminNotes { get; set; }

    /// <summary>Friseur: hair length chosen at booking ("Short" | "Medium" | "Long"); null otherwise.</summary>
    public string? HairLength { get; set; }
    /// <summary>The price actually charged for this booking when it differs from Service.Price
    /// (e.g. long hair). Revenue and price displays use PriceOverride ?? Service.Price.</summary>
    public decimal? PriceOverride { get; set; }

    /// <summary>Beauty: when the customer confirmed online that none of the service's health questions
    /// apply (all "Nein"). Individual answers are deliberately not stored.</summary>
    public DateTime? HealthCheckConfirmedAt { get; set; }
    /// <summary>When the customer confirmed the service's minimum age online.</summary>
    public DateTime? AgeConfirmedAt { get; set; }
    /// <summary>When the aftercare email (Service.AftercareText) was sent — prevents sending twice.</summary>
    public DateTime? AftercareSentAt { get; set; }
    /// <summary>Physio: the Verordnung this appointment counts against (plain reference).</summary>
    public Guid? PrescriptionId { get; set; }
    /// <summary>Nails: stored file names of the customer's inspiration photos (private storage, see InspirationImageStorage).</summary>
    public List<string> InspirationImages { get; set; } = new();
    /// <summary>Assigned room / bed (Service.ResourceIds). Plain reference.</summary>
    public Guid? ResourceId { get; set; }
    /// <summary>Partnermassage: the second therapist (busy for the whole appointment too). Plain reference.</summary>
    public Guid? SecondEmployeeId { get; set; }

    /// <summary>
    /// The name as actually typed on THIS booking's form — snapshotted because CustomerId can
    /// resolve to an existing Customer matched by email/phone whose stored name may differ (a
    /// partner booking under the same email, or someone who knows a stranger's email). The
    /// confirmation page must show what this booker actually entered, never the matched
    /// customer's possibly-different real name. Null on bookings created before this existed.
    /// </summary>
    public string? ContactFirstName { get; set; }
    public string? ContactLastName { get; set; }

    /// <summary>Informational only — the Voucher.Code redeemed against this booking, if any (no FK/nav, same soft-reference shortcut as BrandImportJob.CreatedBy). No payment processing happens here.</summary>
    public string? RedeemedVoucherCode { get; set; }

    /// <summary>
    /// How much of this booking's price was covered by the voucher at redemption time — the
    /// studio still collects (Service.Price - VoucherDiscountAmount) in person. Null unless
    /// RedeemedVoucherCode is set. Snapshotted here (not recomputed later) because the
    /// underlying Voucher's RemainingAmount keeps changing as it's used elsewhere.
    /// </summary>
    public decimal? VoucherDiscountAmount { get; set; }

    /// <summary>Guards VoucherService.RefundVoucherForBookingAsync against refunding the same booking's voucher usage twice (e.g. Cancel then Delete on an already-cancelled booking).</summary>
    public bool VoucherRefunded { get; set; } = false;

    /// <summary>
    /// The treatment package this appointment is a session of (null = ordinary single booking).
    /// A session is only debited once this booking reaches Completed — see TreatmentPackage.
    /// </summary>
    public Guid? TreatmentPackageId { get; set; }

    // Timestamps
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CancelledAt { get; set; }
    public string? CancellationReason { get; set; }

    // Navigation
    public Tenant Tenant { get; set; } = null!;
    public Customer Customer { get; set; } = null!;
    public Service Service { get; set; } = null!;
    public Employee? Employee { get; set; }
    public BusinessLocation? Location { get; set; }
    public TreatmentPackage? TreatmentPackage { get; set; }
    public ICollection<EmailLog> EmailLogs { get; set; } = new List<EmailLog>();

    public static string GenerateBookingNumber(DateOnly date, Guid id)
        => $"BK-{date:yyyyMMdd}-{id.ToString()[..8].ToUpper()}";
}

public enum BookingStatus
{
    Pending,
    Confirmed,
    Cancelled,
    Completed,
    NoShow
}
