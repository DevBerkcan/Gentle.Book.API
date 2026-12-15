using GentleBook.Api.Data.Entities;

namespace GentleBook.Api.Configuration;

// Notizen per Sprache diktieren: Beauty studios only (treatment notes, NiSV protocols), paid
// Pro/Agency plans only (GentleBook pays the OpenAI usage — same rule as the other AI features,
// no Trial), and only after the owner switched it on (TenantSettings.AiDictationEnabled),
// because the dictated audio is processed by OpenAI.
public static class DictationGate
{
    public const string FeatureKey = "ai_dictation";
    public const long MaxAudioBytes = 10 * 1024 * 1024;
    public const int MaxSeconds = 180;

    public static bool IsIndustryAllowed(IndustryType industry) => IndustryFeatures.AppliesTo(IndustryFeatures.Dictation, industry);

    public static bool IsPlanAllowed(SubscriptionPlan plan) =>
        plan is SubscriptionPlan.Professional or SubscriptionPlan.Agency;

    /// <summary>Null when the studio may use dictation, otherwise a German reason.</summary>
    public static string? ValidateAvailability(IndustryType industry, SubscriptionPlan plan)
    {
        if (!IsIndustryAllowed(industry)) return "Das Diktieren von Notizen gibt es für Studios der Branche Beauty.";
        if (!IsPlanAllowed(plan)) return "Notizen diktieren ist in den Tarifen Pro und Agency enthalten.";
        return null;
    }
}
