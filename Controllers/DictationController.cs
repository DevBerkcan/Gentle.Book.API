using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Options;
using GentleBook.Api.Services;
using GentleBook.Api.Services.AI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GentleBook.Api.Controllers;

/// <summary>
/// Notizen per Sprache diktieren (Beauty, Pro/Agency, switched on by the owner) — see DictationGate.
/// The audio is passed straight to OpenAI and not stored; the result is only a suggestion that
/// lands in the note / protocol form, the user still reviews and saves it.
/// </summary>
[ApiController]
[Route("api/dictation")]
[Authorize]
public class DictationController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly AuditService _audit;
    private readonly IAiUsageGate _budget;
    private readonly IOptionsMonitor<AiProviderOptions> _aiOptions;

    public DictationController(GentleBookDbContext db, ITenantContext tenantContext, AuditService audit,
        IAiUsageGate budget, IOptionsMonitor<AiProviderOptions> aiOptions)
    {
        _db = db;
        _tenantContext = tenantContext;
        _audit = audit;
        _budget = budget;
        _aiOptions = aiOptions;
    }

    private string? Role => JwtService.GetRole(User);
    private bool IsOwner => Role is "TenantAdmin" or "SuperAdmin";
    private bool IsAnyAdmin => IsOwner || Role == "LocationAdmin";
    private bool AiConfigured => !string.IsNullOrWhiteSpace(_aiOptions.CurrentValue.ApiKey);

    private sealed record Status(IndustryType Industry, SubscriptionPlan Plan, string? UnavailableReason, bool SwitchedOn, DateTime? EnabledAt)
    {
        public bool Available => UnavailableReason == null;
        public bool Enabled => Available && SwitchedOn;
    }

    private async Task<Status> GetStatusAsync(Guid tenantId)
    {
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        var plan = await RecallGate.GetPlanAsync(_db, tenantId);
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);
        return new Status(industry, plan, DictationGate.ValidateAvailability(industry, plan),
            settings?.AiDictationEnabled == true, settings?.AiDictationEnabledAt);
    }

    private object ToDto(Status s) => new
    {
        industryAllowed = DictationGate.IsIndustryAllowed(s.Industry),
        available = s.Available && AiConfigured,
        unavailableReason = !s.Available ? s.UnavailableReason : AiConfigured ? null : "Der KI-Anbieter ist derzeit nicht eingerichtet.",
        switchedOn = s.SwitchedOn,
        enabled = s.Enabled && AiConfigured,
        enabledAt = s.EnabledAt,
        canToggle = IsOwner,
        maxSeconds = DictationGate.MaxSeconds,
    };

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsAnyAdmin) return Forbid();
        return Ok(ToDto(await GetStatusAsync(tenantId)));
    }

    public record UpdateDictationSettingsDto(bool Enabled);

    [HttpPut("settings")]
    public async Task<IActionResult> UpdateSettings([FromBody] UpdateDictationSettingsDto dto)
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsOwner) return Forbid();

        var status = await GetStatusAsync(tenantId);
        if (dto.Enabled && !status.Available)
            return StatusCode(402, new { message = status.UnavailableReason, feature = DictationGate.FeatureKey, upgrade = DictationGate.IsIndustryAllowed(status.Industry) });

        var settings = await _db.TenantSettings.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (settings == null) return NotFound();
        if (settings.AiDictationEnabled != dto.Enabled)
        {
            settings.AiDictationEnabled = dto.Enabled;
            if (dto.Enabled) settings.AiDictationEnabledAt = DateTime.UtcNow;
            settings.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await _audit.LogAsync(dto.Enabled ? "dictation.enabled" : "dictation.disabled", "TenantSettings", settings.Id.ToString(),
                dto.Enabled ? "Notizen diktieren (KI) eingeschaltet" : "Notizen diktieren (KI) ausgeschaltet", tenantId);
        }
        return Ok(ToDto(await GetStatusAsync(tenantId)));
    }

    /// <summary>mode: note (Behandlungsnotiz) | nisv (NiSV-Behandlungsprotokoll)</summary>
    [HttpPost("transcribe")]
    [RequestSizeLimit(DictationGate.MaxAudioBytes + 1024 * 1024)]
    public async Task<IActionResult> Transcribe([FromForm] IFormFile? audio, [FromForm] double durationSeconds, [FromQuery] string? mode)
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsAnyAdmin) return Forbid();

        var status = await GetStatusAsync(tenantId);
        if (!status.Available)
            return StatusCode(402, new { message = status.UnavailableReason, feature = DictationGate.FeatureKey, upgrade = DictationGate.IsIndustryAllowed(status.Industry) });
        if (!status.SwitchedOn)
            return Conflict(new { message = "Notizen diktieren ist ausgeschaltet. Der Inhaber kann es in den Einstellungen einschalten." });
        if (!AiConfigured)
            return StatusCode(503, new { message = "Der KI-Anbieter ist derzeit nicht eingerichtet." });
        if (audio == null || audio.Length == 0)
            return BadRequest(new { message = "Es wurde keine Aufnahme empfangen." });
        if (audio.Length > DictationGate.MaxAudioBytes)
            return BadRequest(new { message = $"Die Aufnahme ist zu lang. Bitte höchstens {DictationGate.MaxSeconds / 60} Minuten am Stück diktieren." });
        if (!await _budget.IsWithinBudgetAsync(tenantId, HttpContext.RequestAborted))
            return StatusCode(503, new { message = "Das monatliche KI-Budget ist aufgebraucht. Bitte kontaktieren Sie den Support." });

        var dictationMode = string.Equals(mode, "nisv", StringComparison.OrdinalIgnoreCase) ? DictationMode.NisvTreatment : DictationMode.Note;
        var contentType = audio.ContentType ?? "audio/webm";
        var fileName = contentType.Contains("mp4") || contentType.Contains("m4a") ? "diktat.mp4"
            : contentType.Contains("ogg") ? "diktat.ogg"
            : contentType.Contains("wav") ? "diktat.wav"
            : contentType.Contains("mpeg") ? "diktat.mp3"
            : "diktat.webm";

        try
        {
            var service = HttpContext.RequestServices.GetRequiredService<DictationService>();
            await using var stream = audio.OpenReadStream();
            var result = await service.ProcessAsync(tenantId, stream, fileName, contentType,
                Math.Clamp(durationSeconds, 1, DictationGate.MaxSeconds), dictationMode, HttpContext.RequestAborted);
            if (string.IsNullOrWhiteSpace(result.Transcript))
                return UnprocessableEntity(new { message = "In der Aufnahme wurde nichts verstanden. Bitte noch einmal deutlicher sprechen." });
            return Ok(new { transcript = result.Transcript, note = result.Note, nisv = result.Nisv });
        }
        catch (HttpRequestException)
        {
            return StatusCode(502, new { message = "Die Aufnahme konnte gerade nicht verarbeitet werden. Bitte erneut versuchen." });
        }
    }
}
