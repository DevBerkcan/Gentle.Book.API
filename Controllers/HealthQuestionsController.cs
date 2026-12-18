using GentleBook.Api.Data;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>Gesundheitsfragen vor der Buchung (Beauty): public questions per service + admin settings.</summary>
[ApiController]
[Route("api/health-questions")]
public class HealthQuestionsController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public HealthQuestionsController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    [HttpGet("public")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublic([FromQuery] string tenantSlug)
    {
        if (string.IsNullOrWhiteSpace(tenantSlug)) return BadRequest();
        var tenantId = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Slug == tenantSlug.Trim().ToLower() && t.IsActive).Select(t => (Guid?)t.Id).FirstOrDefaultAsync();
        if (tenantId == null) return NotFound();
        if (!await HealthQuestionRules.IsAvailableAsync(_db, tenantId.Value))
            return Ok(new { enabled = false, phone = (string?)null, services = new Dictionary<Guid, object>() });

        var services = await _db.Services.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.IsActive)
            .ToListAsync();
        var phone = await _db.TenantSettings.IgnoreQueryFilters().Where(s => s.TenantId == tenantId).Select(s => s.Phone).FirstOrDefaultAsync();
        return Ok(new
        {
            enabled = true,
            phone,
            services = services
                .Select(s => (s.Id, Questions: HealthQuestionRules.QuestionsFor(s)))
                .Where(x => x.Questions.Count > 0)
                .ToDictionary(x => x.Id, x => x.Questions.Select(q => new { key = q.Key, text = q.Text })),
        });
    }

    private async Task<(Guid tenantId, IActionResult? deny)> RequireAdminAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (JwtService.GetRole(User) is not ("TenantAdmin" or "SuperAdmin" or "LocationAdmin")) return (tenantId, Forbid());
        if (!await HealthQuestionRules.IsAvailableAsync(_db, tenantId))
            return (tenantId, NotFound(new { message = "Gesundheitsfragen gibt es nur für Beauty-Studios." }));
        return (tenantId, null);
    }

    [HttpGet("services")]
    [Authorize]
    public async Task<IActionResult> GetServices()
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var services = await _db.Services.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Category.DisplayOrder).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, s.IsActive, categoryName = s.Category.Name, s.HealthQuestionKeys, s.HealthQuestionCustom })
            .ToListAsync();
        return Ok(new { catalog = HealthQuestionRules.Catalog.Select(c => new { key = c.Key, text = c.Value }), services });
    }

    public record SetHealthQuestionsDto(List<string>? Keys, string? Custom);

    [HttpPut("services/{id:guid}")]
    [Authorize]
    public async Task<IActionResult> SetService(Guid id, [FromBody] SetHealthQuestionsDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var custom = dto.Custom?.Trim();
        if (custom is { Length: > HealthQuestionRules.MaxCustomLength })
            return BadRequest(new { message = $"Die eigene Frage darf höchstens {HealthQuestionRules.MaxCustomLength} Zeichen lang sein." });
        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden" });

        service.HealthQuestionKeys = (dto.Keys ?? new()).Where(HealthQuestionRules.Catalog.ContainsKey).Distinct().ToList();
        service.HealthQuestionCustom = string.IsNullOrEmpty(custom) ? null : custom;
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { service.Id, service.HealthQuestionKeys, service.HealthQuestionCustom });
    }
}
