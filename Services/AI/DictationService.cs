// Services/AI/DictationService.cs
// Notizen per Sprache: audio → text (OpenAI speech-to-text) → tidied note, or — for the NiSV
// treatment protocol — the fields the operator mentioned. The audio is streamed to OpenAI and
// never stored; the transcript is only returned to the browser (nothing is saved until the
// user saves the note/protocol themselves). The model must not add anything that wasn't said.
using System.Text.Json;
using System.Text.RegularExpressions;
using GentleBook.Api.Configuration;

namespace GentleBook.Api.Services.AI;

public enum DictationMode { Note, NisvTreatment }

public sealed record NisvDictationFields(string? BodyArea, string? SkinType, string? Parameters, string? SkinReaction, string? Notes);

public sealed record DictationResult(string Transcript, string? Note, NisvDictationFields? Nisv);

public partial class DictationService
{
    private const string TranscriptionHint =
        "Behandlungsnotiz aus einem Kosmetik- und Laserstudio. Begriffe: Hydrafacial, Microneedling, Peeling, Fruchtsäure, " +
        "Laser, IPL, Diodenlaser, Hochfrequenz, Ultraschall, Fitzpatrick, Hauttyp, Joule, J/cm², Millisekunden, Spotgröße, Rötung, Erythem, Ödem.";

    public const string NoteSystemPrompt =
        "Du bekommst das Diktat einer Kosmetikerin nach einer Behandlung. Formuliere daraus eine knappe, sachliche " +
        "Behandlungsnotiz auf Deutsch. Behalte ALLE genannten Fakten (Produkte, Einstellungen, Hautreaktion, Wünsche, Hinweise) " +
        "und füge NICHTS hinzu: keine Diagnosen, keine Empfehlungen, keine Vermutungen. Kurze Sätze oder Stichpunkte mit \"- \". " +
        "Antworte nur mit der Notiz, ohne Überschrift und ohne Einleitung.";

    public const string NisvSystemPrompt =
        "Du bekommst das Diktat nach einer Laser-, IPL-, HF-, Ultraschall- oder EMS-Behandlung. Übernimm nur, was ausdrücklich " +
        "gesagt wurde, in diese Felder: bodyArea (Behandlungsareal), skinType (Hauttyp nach Fitzpatrick, nur I bis VI), " +
        "parameters (Geräteparameter wie Wellenlänge, Energie, Pulsdauer, Spotgröße, Durchgänge), skinReaction (Hautreaktion/Verlauf), " +
        "notes (alles Weitere). Nicht Gesagtes ist null. Erfinde nichts. " +
        "Antworte AUSSCHLIESSLICH mit JSON: {\"bodyArea\":...,\"skinType\":...,\"parameters\":...,\"skinReaction\":...,\"notes\":...}";

    private readonly OpenAiClient _client;
    private readonly IAiUsageMeter _meter;
    private readonly ILogger<DictationService> _logger;

    public DictationService(OpenAiClient client, IAiUsageMeter meter, ILogger<DictationService> logger)
    {
        _client = client;
        _meter = meter;
        _logger = logger;
    }

    public async Task<DictationResult> ProcessAsync(Guid tenantId, Stream audio, string fileName, string contentType,
        double durationSeconds, DictationMode mode, CancellationToken ct)
    {
        var transcript = await _client.TranscribeAsync(audio, fileName, contentType, TranscriptionHint, ct);
        await _meter.TrackAsync(tenantId, "dictation_transcription", OpenAiClient.TranscriptionModel, 0, 0,
            OpenAiPricing.EstimateTranscriptionCost(Math.Min(durationSeconds, DictationGate.MaxSeconds)), ct);
        if (string.IsNullOrWhiteSpace(transcript)) return new DictationResult("", null, null);

        try
        {
            var completion = await _client.CreateChatCompletionAsync(
                mode == DictationMode.Note ? NoteSystemPrompt : NisvSystemPrompt, transcript, ct);
            await _meter.TrackAsync(tenantId, "dictation_structuring", completion.Model, completion.InputTokens, completion.OutputTokens,
                OpenAiPricing.EstimateCost(completion.Model, completion.InputTokens, completion.OutputTokens), ct);

            return mode == DictationMode.Note
                ? new DictationResult(transcript, CleanNote(completion.Content) ?? transcript, null)
                : new DictationResult(transcript, null, ParseNisv(completion.Content) ?? new NisvDictationFields(null, null, null, null, transcript));
        }
        catch (Exception ex)
        {
            // Transcript is still useful on its own.
            _logger.LogWarning(ex, "Dictation structuring failed for tenant {TenantId}; returning raw transcript", tenantId);
            return mode == DictationMode.Note
                ? new DictationResult(transcript, transcript, null)
                : new DictationResult(transcript, null, new NisvDictationFields(null, null, null, null, transcript));
        }
    }

    public static string? CleanNote(string? content)
    {
        var t = content?.Trim().Trim('"').Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length > 4000 ? t[..4000] : t;
    }

    public static NisvDictationFields? ParseNisv(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(content[start..(end + 1)]);
            string? Get(string name, int max)
            {
                if (!doc.RootElement.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
                var s = v.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                return s.Length > max ? s[..max] : s;
            }
            return new NisvDictationFields(Get("bodyArea", 200), NormalizeSkinType(Get("skinType", 20)),
                Get("parameters", 2000), Get("skinReaction", 2000), Get("notes", 2000));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>"Typ 3", "III", "drei" → "III"; anything else → null (the form only accepts I–VI).</summary>
    public static string? NormalizeSkinType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = SkinTypePrefix().Replace(value.Trim().ToUpperInvariant(), "").Trim().TrimEnd('.');
        return v switch
        {
            "I" or "1" or "EINS" => "I",
            "II" or "2" or "ZWEI" => "II",
            "III" or "3" or "DREI" => "III",
            "IV" or "4" or "VIER" => "IV",
            "V" or "5" or "FÜNF" => "V",
            "VI" or "6" or "SECHS" => "VI",
            _ => null,
        };
    }

    [GeneratedRegex(@"^(HAUTTYP|FITZPATRICK|TYP)\s*")]
    private static partial Regex SkinTypePrefix();
}
