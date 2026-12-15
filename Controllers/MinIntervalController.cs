using GentleBook.Api.Data;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>Mindestabstand zwischen Behandlungen (Beauty): per-service setting for studio admins.</summary>
[ApiController]
[Route("api/min-interval")]
[Authorize]
public class MinIntervalController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public MinIntervalController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    private async Task<(Guid tenantId, IActionResult? deny)> RequireAdminAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (JwtService.GetRole(User) is not ("TenantAdmin" or "SuperAdmin" or "LocationAdmin")) return (tenantId, Forbid());
        if (!await MinIntervalRules.IsAvailableAsync(_db, tenantId))
            return (tenantId, NotFound(new { message = "Den Mindestabstand gibt es nur für Beauty-Studios." }));
        return (tenantId, null);
    }

    [HttpGet("services")]
    public async Task<IActionResult> GetServices()
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        return Ok(await _db.Services.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Category.DisplayOrder).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, s.IsActive, categoryName = s.Category.Name, minIntervalDays = s.MinIntervalDays })
            .ToListAsync());
    }

    public record SetMinIntervalDto(int? Days);

    [HttpPut("services/{id:guid}")]
    public async Task<IActionResult> SetService(Guid id, [FromBody] SetMinIntervalDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        if (dto.Days is < 1 or > MinIntervalRules.MaxDays)
            return BadRequest(new { message = $"Der Abstand muss zwischen 1 und {MinIntervalRules.MaxDays} Tagen liegen." });
        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden" });
        service.MinIntervalDays = dto.Days;
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { service.Id, minIntervalDays = service.MinIntervalDays });
    }
}
