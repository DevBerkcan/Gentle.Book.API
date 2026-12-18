// Data/Entities/Service.cs
namespace GentleBook.Api.Data.Entities;

public class Service
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid CategoryId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int DurationMinutes { get; set; }
    public int BufferTimeMinutes { get; set; } = 0;
    public decimal Price { get; set; }
    public string Currency { get; set; } = "EUR";
    public Guid? LocationId { get; set; }
    public bool IsActive { get; set; } = true;
    public int DisplayOrder { get; set; } = 0;
    /// <summary>NiSV technology used by this treatment (null = not a NiSV treatment). Only enforced while the studio's NiSV module is on.</summary>
    public NisvTechnology? NisvTechnology { get; set; }
    /// <summary>Recommended weeks until the next appointment ("Rhythmus"); null = studio default (TenantSettings.RecallDefaultWeeks).</summary>
    public int? RecallIntervalWeeks { get; set; }

    // ── Preis & Dauer nach Haarlänge (Friseur, HairLengthRules) ──
    // "Kurz" = the normal Price/DurationMinutes. Medium/Long fall back to "Kurz" when not set.
    public bool HairLengthPricing { get; set; }
    public decimal? PriceMedium { get; set; }
    public int? DurationMedium { get; set; }
    public decimal? PriceLong { get; set; }
    public int? DurationLong { get; set; }

    /// <summary>Beauty: minimum days between two bookings of this service for the same customer (MinIntervalRules); null = no rule.</summary>
    public int? MinIntervalDays { get; set; }

    /// <summary>Nails: "Auffüllen"-type service — only bookable within this many days after one of
    /// FollowUpOfServiceIds (or itself). Null = no rule. See FollowUpRules.</summary>
    public int? FollowUpMaxDays { get; set; }
    public List<Guid> FollowUpOfServiceIds { get; set; } = new();

    /// <summary>Beauty: health questions asked before online booking (HealthQuestionRules.Catalog keys) + one own question.</summary>
    public List<string> HealthQuestionKeys { get; set; } = new();
    public string? HealthQuestionCustom { get; set; }

    /// <summary>Minimum age for online booking (e.g. 18 for tattoos); the customer has to confirm it. Null = none.</summary>
    public int? MinimumAge { get; set; }
    /// <summary>Pflegehinweise: sent by email after the appointment was completed (AftercareMailService). Null = no mail.</summary>
    public string? AftercareText { get; set; }

    /// <summary>Rooms / beds this service can take place in (any one must be free). Empty = no room planning.</summary>
    public List<Guid> ResourceIds { get; set; } = new();
    /// <summary>Massage: 2 = Partnermassage — two staff at the same time (Booking.SecondEmployeeId).</summary>
    public int RequiredStaff { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation
    public Tenant Tenant { get; set; } = null!;
    public ServiceCategory Category { get; set; } = null!;
    public BusinessLocation? Location { get; set; }
    public ICollection<ServiceEmployee> ServiceEmployees { get; set; } = new List<ServiceEmployee>();
    public ICollection<Booking> Bookings { get; set; } = new List<Booking>();
}
