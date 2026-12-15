using GentleBook.Api.Data.Entities;

namespace GentleBook.Api.Configuration;

// NiSV-Modul: Beauty studios only (the regulation is about cosmetic use of Laser/IPL, HF,
// Ultraschall and EMS), plan Pro + Agency — plus Trial, the codebase convention that Trial shows
// every non-AI feature so a prospect can try it (same as TreatmentPackageGate/ReferralGate).
// The module is switched on per studio (TenantSettings.NisvEnabled) by the studio's own
// TenantAdmin or by a SuperAdmin. On a downgrade or an industry change all data is kept (it is
// legally required for 10 years) and stays readable; only new entries and the booking
// enforcement stop.
public static class NisvGate
{
    public const string FeatureKey = "nisv";

    /// <summary>§ 3 Abs. 2 Satz 3 NiSV: Beratungsprotokoll/Einverständnis 10 Jahre ab Dokumentation.</summary>
    public const int RetentionYears = 10;

    /// <summary>§ 4 Abs. 3 NiSV: Aktualisierung der Fachkunde mindestens alle fünf Jahre.</summary>
    public const int QualificationValidityYears = 5;

    public const int ExpiryWarningDays = 90;
    public const int MaxSignatureLength = 400_000; // ~300 KB PNG as data URL

    public static bool IsPlanAllowed(SubscriptionPlan plan) =>
        plan is SubscriptionPlan.Trial or SubscriptionPlan.Professional or SubscriptionPlan.Agency;

    public static bool IsIndustryAllowed(IndustryType industry) => IndustryFeatures.AppliesTo(IndustryFeatures.Nisv, industry);

    /// <summary>Null when the module may be switched on, otherwise a German reason.</summary>
    public static string? ValidateAvailability(IndustryType industry, SubscriptionPlan plan)
    {
        if (!IsIndustryAllowed(industry))
            return "Das NiSV-Modul ist nur für Studios der Branche „Beauty“ verfügbar.";
        if (!IsPlanAllowed(plan))
            return "Das NiSV-Modul ist in den Tarifen Pro und Agency enthalten.";
        return null;
    }

    /// <summary>
    /// 31 December of the year in which the 10-year period ends — § 3 Abs. 2 Satz 4 NiSV:
    /// "unverzüglich am Ende des Jahres zu löschen, in dem die Frist endet".
    /// </summary>
    public static DateOnly DeleteAfter(DateTime documentedAtUtc) =>
        new(documentedAtUtc.Year + RetentionYears, 12, 31);

    public static DateOnly DefaultValidUntil(DateOnly certifiedOn) =>
        certifiedOn.AddYears(QualificationValidityYears);

    public static string Label(NisvTechnology t) => t switch
    {
        NisvTechnology.LaserIpl => "Laser / IPL",
        NisvTechnology.HighFrequency => "Hochfrequenz (HF)",
        NisvTechnology.Ultrasound => "Ultraschall",
        NisvTechnology.StimulationFace => "Stimulation Gesicht/Hals (EMS, Magnetfeld)",
        NisvTechnology.MuscleStimulation => "EMS Muskelstimulation (Körper)",
        _ => t.ToString(),
    };

    public static string Paragraph(NisvTechnology t) => t switch
    {
        NisvTechnology.LaserIpl => "§ 5 NiSV",
        NisvTechnology.HighFrequency => "§ 6 NiSV",
        NisvTechnology.Ultrasound => "§ 9 NiSV",
        NisvTechnology.StimulationFace => "§ 7 Abs. 3 NiSV",
        NisvTechnology.MuscleStimulation => "§ 7 Abs. 1 NiSV",
        _ => "NiSV",
    };

    /// <summary>Anwendungen mit Arztvorbehalt (§ 5 Abs. 2, § 6 Abs. 2, § 9 Abs. 2 NiSV) — shown as a warning only.</summary>
    public static string[] PhysicianOnly(NisvTechnology t) => t switch
    {
        NisvTechnology.LaserIpl => new[]
        {
            "Ablative Laseranwendungen",
            "Anwendungen, bei denen die Epidermis als Schutzbarriere verletzt wird",
            "Behandlung von Gefäßveränderungen und pigmentierten Hautveränderungen",
            "Entfernung von Tätowierungen oder Permanent-Make-up",
            "Anwendungen, deren Wirkung nicht auf Haut und Anhangsgebilde beschränkt ist (z. B. Fettgewebereduktion)",
        },
        NisvTechnology.HighFrequency => new[]
        {
            "HF-Anwendungen, bei denen die Epidermis verletzt wird",
            "Thermische Fettgewebereduktion",
            "Behandlung von Gefäßveränderungen oder pigmentierten Hautveränderungen",
        },
        NisvTechnology.Ultrasound => new[]
        {
            "Ultraschallanwendungen, bei denen die Epidermis verletzt wird",
            "Gezielte thermische Gewebekoagulation",
            "Fettgewebereduktion",
        },
        _ => Array.Empty<string>(),
    };

    /// <summary>Keywords in a service name that hint at a physician-only treatment (warning heuristic, never blocking).</summary>
    private static readonly string[] PhysicianOnlyKeywords =
    {
        "tattoo", "tätowier", "permanent", "pmu", "pigment", "altersfleck", "sommersprosse",
        "gefäß", "gefaess", "besenreiser", "couperose", "rosacea", "ablativ", "fett", "lipo",
        "kryo", "hifu", "needling", "fraktional", "co2",
    };

    public static bool LooksPhysicianOnly(string? serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;
        var lower = serviceName.ToLowerInvariant();
        return PhysicianOnlyKeywords.Any(lower.Contains);
    }
}
