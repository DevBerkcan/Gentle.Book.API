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
/// "Kurz vor dem Termin": AI summary of a customer's Kundenakte. Paid Pro/Agency plans (like the
/// other AI features), switched on by the owner, admins only. Generated on demand, never stored.
/// </summary>
[ApiController]
[Route("api/record-summary")]
[Authorize]
public class RecordSummaryController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly AuditService _audit;
    private readonly IAiUsageGate _budget;
    private readonly IOptionsMonitor<AiProviderOptions> _aiOptions;

    public RecordSummaryController(GentleBookDbContext db, ITenantContext tenantContext, AuditService audit,
        IAiUsageGate budget, IOptionsMonitor<AiProviderOptions> aiOptions)
    {
        _db = db;
        _tenantContext = tenantContext;
        _audit = audit;
        _budget = budget;
        _aiOptions = aiOptions;
    }

    public const string FeatureKey = "ai_record_summary";
    private string? Role => JwtService.GetRole(User);
    private bool IsOwner => Role is "TenantAdmin" or "SuperAdmin";
    private bool IsAnyAdmin => IsOwner || Role == "LocationAdmin";
    private bool AiConfigured => !string.IsNullOrWhiteSpace(_aiOptions.CurrentValue.ApiKey);

    public static bool IsPlanAllowed(SubscriptionPlan plan) => plan is SubscriptionPlan.Professional or SubscriptionPlan.Agency;

    private async Task<object> StatusAsync(Guid tenantId)
    {
        var plan = await RecallGate.GetPlanAsync(_db, tenantId);
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);
        var reason = !IsPlanAllowed(plan) ? "Die KI-Zusammenfassung ist in den Tarifen Pro und Agency enthalten."
            : !AiConfigured ? "Der KI-Anbieter ist derzeit nicht eingerichtet." : null;
        return new
        {
            available = reason == null,
            unavailableReason = reason,
            switchedOn = settings?.AiRecordSummaryEnabled == true,
            enabled = reason == null && settings?.AiRecordSummaryEnabled == true,
            enabledAt = settings?.AiRecordSummaryEnabledAt,
            canToggle = IsOwner,
        };
    }

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsAnyAdmin) return Forbid();
        return Ok(await StatusAsync(tenantId));
    }

    public record UpdateRecordSummarySettingsDto(bool Enabled);

    [HttpPut("settings")]
    public async Task<IActionResult> UpdateSettings([FromBody] UpdateRecordSummarySettingsDto dto)
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsOwner) return Forbid();
        if (dto.Enabled && !IsPlanAllowed(await RecallGate.GetPlanAsync(_db, tenantId)))
            return StatusCode(402, new { message = "Die KI-Zusammenfassung ist in den Tarifen Pro und Agency enthalten.", feature = FeatureKey, upgrade = true });

        var settings = await _db.TenantSettings.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (settings == null) return NotFound();
        if (settings.AiRecordSummaryEnabled != dto.Enabled)
        {
            settings.AiRecordSummaryEnabled = dto.Enabled;
            if (dto.Enabled) settings.AiRecordSummaryEnabledAt = DateTime.UtcNow;
            settings.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await _audit.LogAsync(dto.Enabled ? "record_summary.enabled" : "record_summary.disabled", "TenantSettings", settings.Id.ToString(),
                dto.Enabled ? "KI-Zusammenfassung der Kundenakte eingeschaltet" : "KI-Zusammenfassung der Kundenakte ausgeschaltet", tenantId);
        }
        return Ok(await StatusAsync(tenantId));
    }

    [HttpPost("customers/{customerId:guid}")]
    public async Task<IActionResult> Summarize(Guid customerId)
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsAnyAdmin) return Forbid();

        var plan = await RecallGate.GetPlanAsync(_db, tenantId);
        if (!IsPlanAllowed(plan))
            return StatusCode(402, new { message = "Die KI-Zusammenfassung ist in den Tarifen Pro und Agency enthalten.", feature = FeatureKey, upgrade = true });
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (settings?.AiRecordSummaryEnabled != true)
            return Conflict(new { message = "Die KI-Zusammenfassung ist ausgeschaltet. Der Inhaber kann sie in den Einstellungen einschalten." });
        if (!AiConfigured) return StatusCode(503, new { message = "Der KI-Anbieter ist derzeit nicht eingerichtet." });

        var customerExists = await _db.Customers.AnyAsync(c => c.Id == customerId && c.TenantId == tenantId && c.MergedIntoCustomerId == null);
        if (!customerExists) return NotFound(new { message = "Kunde nicht gefunden" });

        var (today, _) = CustomerMarketingRules.StudioNow();
        var text = await RecordSummaryService.BuildRecordTextAsync(_db, tenantId, customerId, today);
        if (text == null)
            return UnprocessableEntity(new { message = "In der Akte stehen noch keine Notizen, die man zusammenfassen könnte." });
        if (!await _budget.IsWithinBudgetAsync(tenantId, HttpContext.RequestAborted))
            return StatusCode(503, new { message = "Das monatliche KI-Budget ist aufgebraucht. Bitte kontaktieren Sie den Support." });

        try
        {
            var service = HttpContext.RequestServices.GetRequiredService<RecordSummaryService>();
            var summary = await service.SummarizeAsync(tenantId, text, HttpContext.RequestAborted);
            if (summary == null)
                return StatusCode(502, new { message = "Die Zusammenfassung konnte gerade nicht erstellt werden. Bitte erneut versuchen." });
            return Ok(new { summary = summary.Summary, attention = summary.Attention, generatedAt = DateTime.UtcNow });
        }
        catch (HttpRequestException)
        {
            return StatusCode(502, new { message = "Die Zusammenfassung konnte gerade nicht erstellt werden. Bitte erneut versuchen." });
        }
    }
}
