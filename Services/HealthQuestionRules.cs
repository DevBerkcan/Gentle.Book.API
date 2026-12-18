using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

/// <summary>
/// Gesundheitsfragen vor der Buchung (Beauty — IndustryFeatures.HealthQuestions). A service can
/// require a few yes/no questions (pregnancy, sunburn, photosensitising medication …). Online
/// booking is only possible when every question is answered "Nein"; any "Ja" means the customer
/// has to talk to the studio first. Data minimisation: only the confirmation time is stored on the
/// booking (Booking.HealthCheckConfirmedAt) — never individual health answers.
/// </summary>
public static class HealthQuestionRules
{
    public const string CustomKey = "custom";
    public const int MaxCustomLength = 300;

    public static readonly IReadOnlyDictionary<string, string> Catalog = new Dictionary<string, string>
    {
        ["pregnancy"] = "Sind Sie schwanger oder stillen Sie?",
        ["sunburn"] = "Hatten Sie in den letzten 2 Wochen einen Sonnenbrand, Solarium oder Selbstbräuner im Behandlungsbereich?",
        ["photosensitive_meds"] = "Nehmen Sie Medikamente, die die Haut lichtempfindlich machen (z. B. bestimmte Antibiotika, Isotretinoin, Johanniskraut)?",
        ["skin_condition"] = "Haben Sie im Behandlungsbereich offene Wunden, Entzündungen, Herpes oder eine akute Hauterkrankung?",
        ["implants"] = "Tragen Sie einen Herzschrittmacher oder Metallimplantate im Behandlungsbereich?",
        ["epilepsy"] = "Leiden Sie an Epilepsie?",
        ["blood_thinners"] = "Nehmen Sie blutverdünnende Medikamente?",
    };

    public static async Task<bool> IsAvailableAsync(GentleBookDbContext db, Guid tenantId)
    {
        var industry = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        return IndustryFeatures.AppliesTo(IndustryFeatures.HealthQuestions, industry);
    }

    /// <summary>The questions of a service as (key, text) — catalog order, then the custom one.</summary>
    public static List<(string Key, string Text)> QuestionsFor(Service s)
    {
        var list = Catalog.Where(c => s.HealthQuestionKeys.Contains(c.Key)).Select(c => (c.Key, c.Value)).ToList();
        if (!string.IsNullOrWhiteSpace(s.HealthQuestionCustom)) list.Add((CustomKey, s.HealthQuestionCustom.Trim()));
        return list;
    }

    /// <summary>
    /// Null when the service has no questions or every question was answered "Nein" (false).
    /// Otherwise a message for the customer. Missing answers count as not answered.
    /// </summary>
    public static string? Validate(Service s, IReadOnlyDictionary<string, bool>? answers, string? studioPhone)
    {
        var questions = QuestionsFor(s);
        if (questions.Count == 0) return null;
        if (answers == null || questions.Any(q => !answers.ContainsKey(q.Key)))
            return "Bitte beantworten Sie die Gesundheitsfragen zu dieser Behandlung.";
        if (questions.Any(q => answers[q.Key]))
            return "Für diese Behandlung ist vorher eine Rücksprache mit dem Studio nötig. Bitte melden Sie sich direkt beim Studio"
                   + (string.IsNullOrWhiteSpace(studioPhone) ? "." : $" ({studioPhone}).");
        return null;
    }
}
