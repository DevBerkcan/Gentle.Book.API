// Services/AI/RecordSummaryService.cs
// "Kurz vor dem Termin": the AI condenses a customer's Kundenakte — recent visits, treatment
// notes, the customer's own booking remarks and (if any) NiSV protocols — into 2–3 sentences
// plus a few "Worauf achten" points. Generated on demand, never stored.
//
// Data minimisation: no name, email, phone or birth date is sent; visits are described by
// date, service and the notes the studio wrote. The model must only summarise what is written.
using System.Text;
using System.Text.Json;
using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services.AI;

public sealed record RecordSummary(string Summary, IReadOnlyList<string> Attention);

public class RecordSummaryService
{
    public const string Feature = "record_summary";
    public const int MaxVisits = 15;
    public const int MaxNoteChars = 800;
    public const int MaxPromptChars = 12000;

    public const string SystemPrompt =
        "Du bist Assistenz in einem Studio (Kosmetik, Friseur, Nägel, Massage o. Ä.). Du bekommst die Kundenakte einer Kundin " +
        "bzw. eines Kunden: frühere Termine mit den Notizen des Studios, Hinweise der Kundin und ggf. Laser-/NiSV-Protokolle.\n" +
        "Fasse für die Mitarbeiterin, die gleich den nächsten Termin hat, das Wichtigste zusammen.\n" +
        "Regeln:\n" +
        "- Deutsch, sachlich, kurz. Nur verwenden, was in der Akte steht. NICHTS erfinden, keine Diagnosen, keine Empfehlungen, " +
        "die nicht in den Notizen stehen.\n" +
        "- summary: 2 bis 3 Sätze (Behandlungsverlauf, Häufigkeit, letzter Stand).\n" +
        "- attention: höchstens 5 kurze Punkte, worauf beim nächsten Termin zu achten ist (z. B. Unverträglichkeiten, Hautreaktionen, " +
        "verwendete Einstellungen/Produkte, Wünsche). Leere Liste, wenn nichts Besonderes vermerkt ist.\n" +
        "Antworte AUSSCHLIESSLICH mit JSON: {\"summary\": \"...\", \"attention\": [\"...\"]}";

    private readonly OpenAiClient _client;
    private readonly IAiUsageMeter _meter;
    private readonly ILogger<RecordSummaryService> _logger;

    public RecordSummaryService(OpenAiClient client, IAiUsageMeter meter, ILogger<RecordSummaryService> logger)
    {
        _client = client;
        _meter = meter;
        _logger = logger;
    }

    /// <summary>The anonymised text the model gets. Null when there is nothing worth summarising.</summary>
    public static async Task<string?> BuildRecordTextAsync(GentleBookDbContext db, Guid tenantId, Guid customerId, DateOnly today)
    {
        var visits = await db.Bookings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.TenantId == tenantId && b.CustomerId == customerId
                        && (b.Status == BookingStatus.Completed || b.Status == BookingStatus.NoShow || b.BookingDate >= today))
            .OrderByDescending(b => b.BookingDate).ThenByDescending(b => b.StartTime)
            .Take(MaxVisits)
            .Select(b => new
            {
                b.BookingDate, b.Status, b.AdminNotes, b.CustomerNotes,
                ServiceName = b.Service != null ? b.Service.Name : "Leistung",
            })
            .ToListAsync();

        var treatments = await db.NisvTreatmentRecords.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.CustomerId == customerId && r.VoidedAt == null)
            .OrderByDescending(r => r.TreatedAt).Take(5)
            .Select(r => new { r.TreatedAt, r.Technology, r.BodyArea, r.SkinType, r.Parameters, r.SkinReaction, r.Notes })
            .ToListAsync();
        var consultation = await db.NisvConsultations.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.CustomerId == customerId && c.VoidedAt == null)
            .OrderByDescending(c => c.ConsultedAt)
            .Select(c => new { c.ConsultedAt, c.ContraindicationNotes, c.MedicalClarificationAdvised, c.MedicalClarificationNote })
            .FirstOrDefaultAsync();

        var hasNotes = visits.Any(v => !string.IsNullOrWhiteSpace(v.AdminNotes) || !string.IsNullOrWhiteSpace(v.CustomerNotes))
                       || treatments.Count > 0
                       || consultation is { ContraindicationNotes: not null and not "" } or { MedicalClarificationAdvised: true };
        if (!hasNotes) return null;

        static string Cut(string? s) => string.IsNullOrWhiteSpace(s) ? "" : (s.Length > MaxNoteChars ? s[..MaxNoteChars] + " …" : s).Replace("\r", " ").Replace("\n", " ");

        var sb = new StringBuilder();
        var completed = visits.Count(v => v.Status == BookingStatus.Completed);
        sb.AppendLine($"Heute: {today:dd.MM.yyyy}. Abgeschlossene Termine in der Auswahl: {completed}.");
        sb.AppendLine("Termine (neueste zuerst):");
        foreach (var v in visits)
        {
            var status = v.Status switch
            {
                BookingStatus.Completed => "abgeschlossen",
                BookingStatus.NoShow => "nicht erschienen",
                _ => "geplant",
            };
            sb.Append($"- {v.BookingDate:dd.MM.yyyy} {v.ServiceName} ({status})");
            if (!string.IsNullOrWhiteSpace(v.AdminNotes)) sb.Append($" | Notiz Studio: {Cut(v.AdminNotes)}");
            if (!string.IsNullOrWhiteSpace(v.CustomerNotes)) sb.Append($" | Hinweis Kundin: {Cut(v.CustomerNotes)}");
            sb.AppendLine();
        }
        if (treatments.Count > 0)
        {
            sb.AppendLine("Laser-/NiSV-Behandlungsprotokolle:");
            foreach (var t in treatments)
                sb.AppendLine($"- {t.TreatedAt:dd.MM.yyyy} {NisvGate.Label(t.Technology)}: Areal {t.BodyArea ?? "–"}, Hauttyp {t.SkinType ?? "–"}, " +
                              $"Parameter {Cut(t.Parameters)}, Hautreaktion {Cut(t.SkinReaction)}{(string.IsNullOrWhiteSpace(t.Notes) ? "" : ", Notiz " + Cut(t.Notes))}");
        }
        if (consultation != null && (!string.IsNullOrWhiteSpace(consultation.ContraindicationNotes) || consultation.MedicalClarificationAdvised))
        {
            sb.Append($"Letzte Beratung {consultation.ConsultedAt:dd.MM.yyyy}: Ausschlusskriterien/Hinweise {Cut(consultation.ContraindicationNotes)}");
            if (consultation.MedicalClarificationAdvised) sb.Append($"; ärztliche Abklärung empfohlen {Cut(consultation.MedicalClarificationNote)}");
            sb.AppendLine();
        }

        var text = sb.ToString();
        return text.Length > MaxPromptChars ? text[..MaxPromptChars] : text;
    }

    public async Task<RecordSummary?> SummarizeAsync(Guid tenantId, string recordText, CancellationToken ct)
    {
        var completion = await _client.CreateChatCompletionAsync(SystemPrompt, recordText, ct);
        await _meter.TrackAsync(tenantId, Feature, completion.Model, completion.InputTokens, completion.OutputTokens,
            OpenAiPricing.EstimateCost(completion.Model, completion.InputTokens, completion.OutputTokens), ct);
        var result = Parse(completion.Content);
        if (result == null) _logger.LogWarning("Record summary for tenant {TenantId} was unusable", tenantId);
        return result;
    }

    public static RecordSummary? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(content[start..(end + 1)]);
            var summary = doc.RootElement.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(summary)) return null;
            if (summary.Length > 1000) summary = summary[..1000];
            var attention = new List<string>();
            if (doc.RootElement.TryGetProperty("attention", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var item in a.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString()?.Trim() is { Length: > 0 } p)
                        attention.Add(p.Length > 200 ? p[..200] : p);
            return new RecordSummary(summary, attention.Take(5).ToList());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
