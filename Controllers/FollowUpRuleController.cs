using GentleBook.Api.Data;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>Auffüll-Regel (Nails): per-service setting for studio admins. See FollowUpRules.</summary>
[ApiController]
[Route("api/follow-up-rule")]
[Authorize]
public class FollowUpRuleController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public FollowUpRuleController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    private async Task<(Guid tenantId, IActionResult? deny)> RequireAdminAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (JwtService.GetRole(User) is not ("TenantAdmin" or "SuperAdmin" or "LocationAdmin")) return (tenantId, Forbid());
        if (!await FollowUpRules.IsAvailableAsync(_db, tenantId))
            return (tenantId, NotFound(new { message = "Die Auffüll-Regel gibt es nur für Nagelstudios." }));
        return (tenantId, null);
    }

    [HttpGet("services")]
    public async Task<IActionResult> GetServices()
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var services = await _db.Services.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Category.DisplayOrder).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, s.IsActive, categoryName = s.Category.Name, s.FollowUpMaxDays, s.FollowUpOfServiceIds })
            .ToListAsync();
        return Ok(services);
    }

    public record SetFollowUpDto(int? MaxDays, List<Guid>? PredecessorIds);

    [HttpPut("services/{id:guid}")]
    public async Task<IActionResult> SetService(Guid id, [FromBody] SetFollowUpDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        if (dto.MaxDays is < 1 or > FollowUpRules.MaxDays)
            return BadRequest(new { message = $"Der Zeitraum muss zwischen 1 und {FollowUpRules.MaxDays} Tagen liegen." });

        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden" });

        var requested = (dto.PredecessorIds ?? new()).Where(p => p != id).Distinct().ToList();
        var valid = await _db.Services.Where(s => s.TenantId == tenantId && requested.Contains(s.Id)).Select(s => s.Id).ToListAsync();
        if (dto.MaxDays != null && valid.Count == 0)
            return BadRequest(new { message = "Bitte mindestens eine Vorgänger-Leistung wählen (z. B. „Neumodellage“)." });

        service.FollowUpMaxDays = dto.MaxDays;
        service.FollowUpOfServiceIds = dto.MaxDays == null ? new() : valid;
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { service.Id, service.FollowUpMaxDays, service.FollowUpOfServiceIds });
    }
}
