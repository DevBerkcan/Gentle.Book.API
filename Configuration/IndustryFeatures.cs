using GentleBook.Api.Data.Entities;

namespace GentleBook.Api.Configuration;

/// <summary>
/// Central list of industry-specific extras ("Branchenfunktionen"): which feature belongs to
/// which industry, which plans include it, and whether the studio switches it on itself.
/// The individual gates (NisvGate, DictationGate, IntakeFormIndustryGate) read their industry
/// list from here, the SuperAdmin "Branche" tab lists everything from here, and the studio's
/// admin menu asks /api/tenant/industry-features. A new industry extra only needs an entry here.
/// </summary>
public static class IndustryFeatures
{
    public const string Nisv = "nisv";
    public const string Dictation = "dictation";
    public const string IntakeForms = "intake_forms";
    public const string ColorRecords = "color_records";
    public const string HairLengthPricing = "hair_length_pricing";
    public const string MinInterval = "min_interval";
    public const string FollowUpRule = "follow_up_rule";
    public const string HealthQuestions = "health_questions";
    public const string Prescriptions = "prescriptions";
    public const string WalkIn = "walk_in";
    public const string TattooRequests = "tattoo_requests";
    public const string InspirationPhotos = "inspiration_photos";
    public const string Resources = "resources";
    public const string PartnerBooking = "partner_booking";

    public sealed record Feature(
        string Key,
        string Label,
        string Description,
        IReadOnlyList<IndustryType> Industries,
        string PlanLabel,
        Func<SubscriptionPlan, bool> PlanAllowed,
        /// <summary>True when the studio (or SuperAdmin) switches it on via a TenantSettings flag.</summary>
        bool HasSwitch);

    public static readonly IReadOnlyList<Feature> All = new[]
    {
        new Feature(Nisv, "NiSV-Dokumentation",
            "Fachkunde, Gerätebuch, Beratungs- und Behandlungsprotokolle für Laser/IPL, HF, Ultraschall und EMS; Buchung nur bei gültiger Fachkunde.",
            new[] { IndustryType.Beauty }, "Pro, Agency, Testphase",
            NisvGate.IsPlanAllowed, HasSwitch: true),
        new Feature(Dictation, "Notizen diktieren (KI)",
            "Behandlungsnotizen und NiSV-Protokolle per Sprache erfassen; die KI bereitet den Text auf.",
            new[] { IndustryType.Beauty }, "Pro, Agency",
            DictationGate.IsPlanAllowed, HasSwitch: true),
        new Feature(IntakeForms, "Digitale Anamnesebögen",
            "Formulare, die Kundinnen vor dem Termin online ausfüllen (Vorlagen je Branche).",
            new[] { IndustryType.Beauty, IndustryType.Hairdresser, IndustryType.Nail, IndustryType.Barbershop, IndustryType.Tattoo, IndustryType.Massage },
            "Agency, Testphase",
            p => AgencyFeatureGate.ValidateNonAiForPlan(p) == null, HasSwitch: false),
        new Feature(ColorRecords, "Farb- & Design-Kartei",
            "Friseur: Farbrezepturen (Nuancen, Oxidant, Einwirkzeit …). Nails: Designs (Technik, Farben, Form/Länge). Mit „Letzte übernehmen“.",
            new[] { IndustryType.Hairdresser, IndustryType.Nail }, "Pro, Agency, Testphase",
            p => p is SubscriptionPlan.Trial or SubscriptionPlan.Professional or SubscriptionPlan.Agency, HasSwitch: false),
        new Feature(HairLengthPricing, "Preis & Dauer nach Haarlänge",
            "Pro Leistung Preis und Dauer für kurze, mittellange und lange Haare; Kundinnen wählen ihre Haarlänge bei der Online-Buchung.",
            new[] { IndustryType.Hairdresser }, "alle Tarife",
            _ => true, HasSwitch: false),
        new Feature(MinInterval, "Mindestabstand zwischen Behandlungen",
            "Pro Leistung ein Mindestabstand in Tagen (z. B. Laser 28 Tage); zu frühe Online-Buchungen werden abgelehnt, im Kalender gibt es eine Warnung.",
            new[] { IndustryType.Beauty }, "alle Tarife",
            _ => true, HasSwitch: false),
        new Feature(FollowUpRule, "Auffüll-Regel",
            "Leistungen wie „Auffüllen“ nur innerhalb von z. B. 4 Wochen nach der letzten Modellage buchbar – danach muss „Neumodellage“ gebucht werden.",
            new[] { IndustryType.Nail }, "alle Tarife",
            _ => true, HasSwitch: false),
        new Feature(HealthQuestions, "Gesundheitsfragen vor der Buchung",
            "Pro Leistung Ja/Nein-Fragen (z. B. Schwangerschaft, Sonnenbrand, Medikamente); bei einem „Ja“ ist vorher eine Rücksprache mit dem Studio nötig statt der Online-Buchung.",
            new[] { IndustryType.Beauty }, "alle Tarife",
            _ => true, HasSwitch: false),
        new Feature(Prescriptions, "Verordnungen & Serientermine",
            "Heilmittelverordnungen pro Patient (Einheiten, Frequenz, Behandlungsbeginn) mit Restzähler; Serientermine im Rhythmus in einem Schritt buchen; Kasse/privat pro Patient.",
            new[] { IndustryType.Physio }, "alle Tarife",
            _ => true, HasSwitch: false),
        new Feature(WalkIn, "Walk-in-Warteschlange",
            "Kunden ohne Termin setzen sich online oder am Tablet im Laden auf die Liste und sehen Position und Wartezeit; der Shop ruft sie auf.",
            new[] { IndustryType.Barbershop }, "alle Tarife",
            _ => true, HasSwitch: true),
        new Feature(TattooRequests, "Anfragen mit Referenzbildern",
            "Kundinnen schicken Motividee, Körperstelle, Größe und Referenzbilder; das Studio antwortet mit Preisrahmen und Buchungslink.",
            new[] { IndustryType.Tattoo }, "alle Tarife",
            _ => true, HasSwitch: true),
        new Feature(InspirationPhotos, "Inspirationsfoto bei der Buchung",
            "Nach der Online-Buchung können Kundinnen bis zu 3 Bilder ihres Wunschdesigns hochladen; das Studio sieht sie im Termin.",
            new[] { IndustryType.Nail }, "alle Tarife",
            _ => true, HasSwitch: false),
        new Feature(Resources, "Räume & Liegen einplanen",
            "Leistungen brauchen zusätzlich einen freien Raum bzw. eine Liege; freie Zeiten berücksichtigen das, Räume werden automatisch zugeteilt.",
            new[] { IndustryType.Massage, IndustryType.Beauty, IndustryType.Physio }, "alle Tarife",
            _ => true, HasSwitch: false),
        new Feature(PartnerBooking, "Partnermassage",
            "Leistungen mit zwei Therapeut:innen gleichzeitig; die zweite Person wird automatisch zugeteilt und ist für den Termin belegt.",
            new[] { IndustryType.Massage }, "alle Tarife",
            _ => true, HasSwitch: false),
    };

    public static Feature? Get(string key) => All.FirstOrDefault(f => f.Key == key);

    public static bool AppliesTo(string key, IndustryType industry) =>
        Get(key)?.Industries.Contains(industry) == true;

    public static bool? GetSwitch(TenantSettings? settings, string key) => key switch
    {
        Nisv => settings?.NisvEnabled == true,
        Dictation => settings?.AiDictationEnabled == true,
        WalkIn => settings?.WalkInEnabled == true,
        TattooRequests => settings?.RequestsEnabled == true,
        _ => null,
    };

    /// <summary>Sets the TenantSettings flag of a switchable feature. Returns false for unknown / non-switchable keys.</summary>
    public static bool SetSwitch(TenantSettings settings, string key, bool enabled, DateTime nowUtc)
    {
        switch (key)
        {
            case Nisv:
                settings.NisvEnabled = enabled;
                if (enabled && settings.NisvEnabledAt == null) settings.NisvEnabledAt = nowUtc;
                return true;
            case Dictation:
                settings.AiDictationEnabled = enabled;
                if (enabled) settings.AiDictationEnabledAt = nowUtc;
                return true;
            case WalkIn:
                settings.WalkInEnabled = enabled;
                return true;
            case TattooRequests:
                settings.RequestsEnabled = enabled;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Usable right now: right industry, plan includes it, and (if switchable) switched on.</summary>
    public static bool IsActive(Feature f, IndustryType industry, SubscriptionPlan plan, TenantSettings? settings) =>
        f.Industries.Contains(industry) && f.PlanAllowed(plan) && (!f.HasSwitch || GetSwitch(settings, f.Key) == true);
}
