namespace GentleBook.Api.Data.Entities;

public class Customer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastVisit { get; set; }
    public int TotalBookings { get; set; } = 0;
    public int NoShowCount { get; set; } = 0;
    public string? Notes { get; set; }
    public bool IsEmailVerified { get; set; } = false;
    public string? EmailVerificationToken { get; set; }
    public DateTime? EmailVerificationTokenExpiry { get; set; }
    public DateTime? ConsentGivenAt { get; set; }
    public int LoyaltyPoints { get; set; } = 0;

    /// <summary>
    /// Secret for the customer's permanent personal Studio-Pass (/pass/{token}): next appointment,
    /// manage/rebook, open package sessions, stamps, rewards, "Freundin einladen". Random 256-bit,
    /// created lazily (first confirmation email / first studio "copy pass link"); renewable by the
    /// studio; cleared on GDPR erasure. Never shared publicly — unlike ReferralCode.
    /// </summary>
    public string? PassToken { get; set; }

    /// <summary>Short public code for this customer's referral link (/booking/{slug}/book?ref=CODE). Safe to share via WhatsApp — grants no access to anything.</summary>
    public string? ReferralCode { get; set; }

    /// <summary>Set when the studio merged this (duplicate) record into another one — see
    /// CustomerMergeRules. The row stays (anonymized) for history; lists and search hide it.</summary>
    public Guid? MergedIntoCustomerId { get; set; }
    public DateTime? MergedAt { get; set; }

    // ── Erinnerungs-/Werbe-E-Mails (§ 7 Abs. 2 UWG: nur mit ausdrücklicher Einwilligung) ──
    // See CustomerMarketingRules. Consent is only "given" once confirmed (double opt-in link)
    // or recorded by the studio (e.g. signed paper form). An opt-out clears MarketingConsentAt.
    public DateTime? MarketingConsentAt { get; set; }
    /// <summary>Where the consent came from, e.g. "Online-Buchung (Double-Opt-In)" or "Im Studio erfasst".</summary>
    public string? MarketingConsentSource { get; set; }
    /// <summary>Checkbox ticked online, confirmation link not clicked yet.</summary>
    public DateTime? MarketingConsentRequestedAt { get; set; }
    public DateTime? MarketingOptOutAt { get; set; }
    /// <summary>Random secret for the confirm / unsubscribe links. Cleared on GDPR erasure.</summary>
    public string? MarketingToken { get; set; }
    /// <summary>Last "Zeit für Ihren nächsten Termin" email — prevents reminding twice for the same visit.</summary>
    public DateTime? LastRecallSentAt { get; set; }

    /// <summary>Physio: "Gesetzlich" | "Privat" | "Selbstzahler" (display/filter only).</summary>
    public string? InsuranceType { get; set; }

    // Navigation
    public Tenant Tenant { get; set; } = null!;
    public ICollection<Booking> Bookings { get; set; } = new List<Booking>();
    public string FullName => $"{FirstName} {LastName}";
    public Guid? EmployeeId { get; set; }
    public Employee? Employee { get; set; }
}
