// Services/AI/RecallTextGenerator.cs
// Persönliche Terminerinnerungen: lets the AI write the subject line and the short intro of a
// reminder email ("Zeit für Ihren nächsten Termin"), tailored to the last treatment and rhythm.
//
// Data minimisation: the model only sees the studio name/industry, the service name, dates and
// counts — never the customer's name, email, phone or treatment notes (often health data,
// Art. 9 DSGVO). The greeting with the first name is added by EmailService afterwards.
// Any failure (no key, budget used up, bad output) returns null → the standard text is used.
using System.Text.Json;
using System.Text.RegularExpressions;
using GentleBook.Api.Configuration;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Options;
using Microsoft.Extensions.Options;

namespace GentleBook.Api.Services.AI;

public sealed record RecallTextInput(
    string StudioName,
    IndustryType Industry,
    string? LastServiceName,
    DateOnly? LastVisitDate,
    int WeeksSinceLastVisit,
    int IntervalWeeks,
    int CompletedVisits);

public sealed record RecallText(string Subject, string Intro);

public partial class RecallTextGenerator
{
    public const string Feature = "recall_email_personalization";
    public const int MaxSubjectLength = 90;
    public const int MaxIntroLength = 600;

    private readonly OpenAiClient _client;
    private readonly IAiUsageGate _gate;
    private readonly IAiUsageMeter _meter;
    private readonly IOptionsMonitor<AiProviderOptions> _options;
    private readonly ILogger<RecallTextGenerator> _logger;

    public RecallTextGenerator(OpenAiClient client, IAiUsageGate gate, IAiUsageMeter meter,
        IOptionsMonitor<AiProviderOptions> options, ILogger<RecallTextGenerator> logger)
    {
        _client = client;
        _gate = gate;
        _meter = meter;
        _options = options;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.CurrentValue.ApiKey);

    public async Task<RecallText?> GenerateAsync(Guid tenantId, RecallTextInput input, CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        if (!await _gate.IsWithinBudgetAsync(tenantId, ct)) return null;
        try
        {
            var completion = await _client.CreateChatCompletionAsync(SystemPrompt, BuildUserPrompt(input), ct);
            await _meter.TrackAsync(tenantId, Feature, completion.Model, completion.InputTokens, completion.OutputTokens,
                OpenAiPricing.EstimateCost(completion.Model, completion.InputTokens, completion.OutputTokens), ct);
            var text = Parse(completion.Content);
            if (text == null) _logger.LogWarning("AI recall text for tenant {TenantId} was unusable, falling back to standard text", tenantId);
            return text;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI recall text failed for tenant {TenantId}, falling back to standard text", tenantId);
            return null;
        }
    }

    public const string SystemPrompt =
        "Du schreibst für ein Studio (Beauty, Friseur, Kosmetik o. Ä.) eine kurze, freundliche E-Mail-Erinnerung " +
        "an eine Stammkundin bzw. einen Stammkunden, dass der nächste Termin fällig ist.\n" +
        "Regeln:\n" +
        "- Deutsch, Sie-Form, warm und persönlich, aber nicht aufdringlich. Keine Emojis.\n" +
        "- Keine Anrede/Begrüßung und keine Grußformel (werden automatisch ergänzt). Keinen Namen verwenden.\n" +
        "- Beziehe dich auf die letzte Behandlung und erkläre in einem Satz, warum regelmäßige Termine dafür sinnvoll sind.\n" +
        "- KEINE Rabatte, Preise, Gutscheine oder Aktionen erfinden. Keine Heilversprechen, keine medizinischen Aussagen.\n" +
        "- Keine Links, keine Telefonnummern, keine Platzhalter.\n" +
        "- Betreff höchstens 70 Zeichen, Text 2 bis 3 Sätze, höchstens 400 Zeichen.\n" +
        "Antworte AUSSCHLIESSLICH mit JSON: {\"subject\": \"...\", \"intro\": \"...\"}";

    private static readonly Dictionary<IndustryType, string> IndustryLabels = new()
    {
        [IndustryType.Hairdresser] = "Friseursalon",
        [IndustryType.Beauty] = "Kosmetik-/Beautystudio",
        [IndustryType.Massage] = "Massagepraxis",
        [IndustryType.Nail] = "Nagelstudio",
        [IndustryType.Barbershop] = "Barbershop",
        [IndustryType.Tattoo] = "Tattoostudio",
        [IndustryType.Physio] = "Physiotherapiepraxis",
        [IndustryType.Other] = "Studio",
    };

    public static string BuildUserPrompt(RecallTextInput i)
    {
        var lines = new List<string>
        {
            $"Studio: {i.StudioName} ({IndustryLabels.GetValueOrDefault(i.Industry, "Studio")})",
            $"Letzte Behandlung: {i.LastServiceName ?? "unbekannt"}" + (i.LastVisitDate is { } d ? $" am {d:dd.MM.yyyy}" : ""),
            $"Seit dem letzten Besuch: {i.WeeksSinceLastVisit} Wochen",
            $"Empfohlener Rhythmus: alle {i.IntervalWeeks} Wochen",
            $"Bisherige Besuche: {i.CompletedVisits}",
        };
        return string.Join("\n", lines);
    }

    /// <summary>Validates the model output; null when it isn't usable as an email text.</summary>
    public static RecallText? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var json = content.Trim();
        // Tolerate ```json fences.
        var start = json.IndexOf('{');
        var end = json.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        json = json[start..(end + 1)];

        string? subject, intro;
        try
        {
            using var doc = JsonDocument.Parse(json);
            subject = doc.RootElement.TryGetProperty("subject", out var s) ? s.GetString() : null;
            intro = doc.RootElement.TryGetProperty("intro", out var t) ? t.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }

        subject = Clean(subject);
        intro = Clean(intro);
        if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(intro)) return null;
        if (subject.Length > MaxSubjectLength || intro.Length > MaxIntroLength) return null;
        // Guardrails against made-up offers, links or template placeholders.
        if (Forbidden().IsMatch(subject) || Forbidden().IsMatch(intro)) return null;
        return new RecallText(subject, intro);
    }

    private static string? Clean(string? v) =>
        v == null ? null : Regex.Replace(v.Replace("\r", " ").Replace("\n", " "), @"\s{2,}", " ").Trim().Trim('"');

    [GeneratedRegex(@"https?://|www\.|@|\[|\]|\{|\}|<|>|%|€|\bEUR\b|\bRabatt|\bGutschein|\bgratis\b|\bkostenlos", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();
}
