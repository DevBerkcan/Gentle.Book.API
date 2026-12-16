// Data/Entities/TenantSettings.cs
namespace GentleBook.Api.Data.Entities;

public class TenantSettings
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }

    // ── Branding ──────────────────────────────────────────────
    public string CompanyName { get; set; } = string.Empty;
    public string? Tagline { get; set; }
    public string? LogoUrl { get; set; }
    public string PrimaryColor { get; set; } = "#000000";
    public string SecondaryColor { get; set; } = "#ffffff";
    public string AccentColor { get; set; } = "#cccccc";

    // ── Contact Info ──────────────────────────────────────────
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }
    public string? Address { get; set; }

    // ── Legal (per-studio, see LEGAL_AUDIT_2026-09-06.md BLOCKER "Studiospezifischer
    // Datenschutzlink/-text fehlt") ────────────────────────────
    // The studio (data controller for its own customers' booking data) gets its own privacy
    // policy / imprint link shown on its booking page, instead of only GentleBook's own generic
    // ones. HTTPS-only is enforced at write time (TenantController.UpdateSettings) — never
    // trust a stored scheme, a javascript:/data: URL here would render as a clickable link on
    // every public booking page.
    public string? PrivacyUrl { get; set; }
    public string? ImprintUrl { get; set; }

    // ── Preisrechner (Professional + Agency) ──────────────────
    // External price-calculator URL, set ONLY by a SuperAdmin (SuperAdminController), read by
    // the studio's admins via GET /api/tenant/price-calculator — see PriceCalculatorGate. Kept
    // on a downgrade (just not served) so a re-upgrade brings the same link back.
    public string? PriceCalculatorUrl { get; set; }

    // ── Billing Address (structured, for Mollie + CRM invoicing) ──
    public string? LegalCompanyName { get; set; }
    public string? BillingStreet { get; set; }
    public string? BillingZipCode { get; set; }
    public string? BillingCity { get; set; }
    public string? BillingCountry { get; set; } // ISO 3166-1 alpha-2, e.g. "DE"
    public string? VatId { get; set; }

    public bool HasCompleteBillingProfile =>
        !string.IsNullOrWhiteSpace(LegalCompanyName) &&
        !string.IsNullOrWhiteSpace(BillingStreet) &&
        !string.IsNullOrWhiteSpace(BillingZipCode) &&
        !string.IsNullOrWhiteSpace(BillingCity) &&
        !string.IsNullOrWhiteSpace(BillingCountry);

    // ── Booking Configuration ─────────────────────────────────
    public int BookingIntervalMinutes { get; set; } = 30;
    public int MaxAdvanceBookingDays { get; set; } = 60;
    public string TimeZone { get; set; } = "Europe/Berlin";
    public string DefaultCurrency { get; set; } = "EUR";

    // ── Custom Texts ──────────────────────────────────────────
    public string? WelcomeMessage { get; set; }
    public string? CancellationPolicy { get; set; }

    // ── Cancellation Policy ───────────────────────────────────
    public int CancellationHoursNotice { get; set; } = 0;    // 0 = immer kostenlos stornierbar
    public decimal CancellationFeePercent { get; set; } = 0m; // % des Servicepreises als Stornogebühr

    // ── Linktree Customization ────────────────────────────────
    public string LinktreeStyle { get; set; } = "gradient";
    public string? LinktreeConfig { get; set; } // JSON blob for fine-grained design

    // Agency-exclusive chat booking assistant widget, shown bottom-right on the public booking
    // page alongside (never instead of) the click-through wizard. A dedicated column rather than
    // folded into LinktreeConfig's JSON blob — that blob is fine-grained visual preferences
    // (colors, layout), this is a real feature on/off switch, same idiom as
    // TenantIndustrySettings.IsFinderEnabled for the rule-based Finder.
    public bool IsChatbotEnabled { get; set; } = false;

    // Admin-tunable cost/abuse control: max free-text messages (i.e. real LLM calls, see
    // PublicAiChatbotController) a single conversation may send before the widget declines
    // further AI turns and points the customer to the studio directly. Counted per AiConversation,
    // not per customer/IP — there's no customer identity on this anonymous endpoint.
    public int ChatbotMaxMessagesPerConversation { get; set; } = 20;

    // Second, independent cap: without this, a visitor could trivially reset the per-conversation
    // counter above by just reloading the widget (a new browser-side conversationId starts at 0
    // again) and burn through the tenant's whole monthly AI budget alone. Enforced per IP address
    // (hashed, see AiConversation.VisitorHash) across a rolling UTC calendar day — there's no
    // login/session token on this anonymous endpoint, so IP+day is the closest available proxy for
    // "one visitor," same idiom already used for the platform-wide finder-limit rate limiter.
    public int ChatbotMaxMessagesPerVisitorPerDay { get; set; } = 30;

    // ── AI Brand Import (website → branding draft) ────────────
    // The admin must explicitly confirm they're entitled to use this website's content/branding
    // before any analysis runs (see spec section 15 "Datenschutz und Rechte"). Stored here rather
    // than a separate TENANT_WEBSITE_SETTINGS table since Website already lives on this entity.
    public bool WebsiteConsentConfirmed { get; set; }
    public DateTime? WebsiteConsentConfirmedAt { get; set; }
    public Guid? WebsiteConsentConfirmedBy { get; set; }
    public DateTime? LastBrandAnalysisOn { get; set; }
    public string? LastBrandAnalysisStatus { get; set; } // mirrors BrandImportJobStatus as string

    // ── Treuepunkte (Agency) ───────────────────────────────────
    public int LoyaltyPointsPerBooking { get; set; } = 0; // 0 = Feature deaktiviert

    // ── Stammkunden-Belohnung (Agency) ──────────────────────────
    public int LoyaltyRewardEveryNVisits { get; set; } = 0; // 0 = deaktiviert
    public string LoyaltyRewardType { get; set; } = "MonetaryValue"; // "MonetaryValue" | "PercentageDiscount" | "SessionPackage"
    public decimal? LoyaltyRewardValue { get; set; }

    // ── Freunde machen Freude (Trial/Professional/Agency, see ReferralGate) ──
    // Off by default — a studio opts in and states its own reward (e.g. "Nail-Art-Upgrade beim
    // nächsten Besuch"); both the referrer and the new customer get it once the new customer's
    // first appointment is completed.
    public bool ReferralEnabled { get; set; } = false;
    public string? ReferralRewardText { get; set; } // ≤ 300 chars, enforced in ReferralsController

    // ── Team-Reports (Agency) ──────────────────────────────────
    public string DigestFrequency { get; set; } = "None"; // "None" | "Daily" | "Weekly"

    // ── Eigene Domain (Agency) ─────────────────────────────────
    // No automatic Vercel provisioning yet (see plan) — SuperAdmin flips CustomDomainStatus to
    // "Verified" by hand once the domain has been added in the Vercel dashboard.
    public string? CustomDomain { get; set; }
    public string CustomDomainStatus { get; set; } = "None"; // "None" | "PendingVerification" | "Verified" | "Failed"
    public DateTime? CustomDomainRequestedAt { get; set; }

    // NiSV-Modul (Configuration/NisvGate.cs): Beauty + Pro/Agency, switched on by the studio
    // admin or a SuperAdmin. Turning it off keeps every protocol (10-year retention).
    public bool NisvEnabled { get; set; } = false;
    public DateTime? NisvEnabledAt { get; set; }

    /// <summary>Default rhythm in weeks for "Kunden erinnern" when a service has no own interval.</summary>
    public int RecallDefaultWeeks { get; set; } = 6;
    /// <summary>Optional personal text for the reminder email (plain text, max 2000).</summary>
    public string? RecallEmailText { get; set; }
    /// <summary>Send reminders automatically every morning to due customers with consent (RecallAutoSendService).</summary>
    public bool RecallAutoSend { get; set; }
    /// <summary>Let AI write subject + intro of each reminder (RecallTextGenerator). Pro/Agency only.</summary>
    public bool RecallAiPersonalize { get; set; }

    /// <summary>Notizen per Sprache diktieren (Beauty, Pro/Agency) — switched on deliberately by the
    /// owner because the audio (often health data) is processed by OpenAI. See DictationGate.</summary>
    public bool AiDictationEnabled { get; set; }
    public DateTime? AiDictationEnabledAt { get; set; }

    /// <summary>"Kurz vor dem Termin" — AI summary of the Kundenakte (Pro/Agency), switched on by the
    /// owner because treatment notes (possibly health data) are processed by OpenAI.</summary>
    public bool AiRecordSummaryEnabled { get; set; }
    public DateTime? AiRecordSummaryEnabledAt { get; set; }

    /// <summary>Barbershop: Walk-in-Warteschlange switched on (WalkInController).</summary>
    public bool WalkInEnabled { get; set; }

    /// <summary>Tattoo: customers can send a request (motif, images) instead of booking directly.</summary>
    public bool RequestsEnabled { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation
    public Tenant Tenant { get; set; } = null!;
}
