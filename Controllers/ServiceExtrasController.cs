using GentleBook.Api.Data;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>Mindestalter und Pflegehinweise pro Leistung (all industries; e.g. tattoo 18+, laser aftercare).</summary>
[ApiController]
[Route("api/service-extras")]
public class ServiceExtrasController : ControllerBase
{
    public const int MaxAftercareLength = 4000;
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public ServiceExtrasController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    /// <summary>Minimum age per service for the public booking page (only services that have one).</summary>
    [HttpGet("public")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublic([FromQuery] string tenantSlug)
    {
        if (string.IsNullOrWhiteSpace(tenantSlug)) return BadRequest();
        var tenantId = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Slug == tenantSlug.Trim().ToLower() && t.IsActive).Select(t => (Guid?)t.Id).FirstOrDefaultAsync();
        if (tenantId == null) return NotFound();
        var ages = await _db.Services.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.IsActive && s.MinimumAge != null && s.MinimumAge > 0)
            .ToDictionaryAsync(s => s.Id, s => s.MinimumAge!.Value);
        return Ok(new { minimumAge = ages });
    }

    private (Guid tenantId, IActionResult? deny) RequireAdmin()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        return JwtService.GetRole(User) is "TenantAdmin" or "SuperAdmin" or "LocationAdmin" ? (tenantId, null) : (tenantId, Forbid());
    }

    [HttpGet("services")]
    [Authorize]
    public async Task<IActionResult> GetServices()
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return deny;
        return Ok(await _db.Services.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Category.DisplayOrder).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, s.IsActive, categoryName = s.Category.Name, s.MinimumAge, s.AftercareText })
            .ToListAsync());
    }

    public record SaveServiceExtrasDto(int? MinimumAge, string? AftercareText);

    [HttpPut("services/{id:guid}")]
    [Authorize]
    public async Task<IActionResult> SetService(Guid id, [FromBody] SaveServiceExtrasDto dto)
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return deny;
        if (dto.MinimumAge is < 1 or > 99) return BadRequest(new { message = "Das Mindestalter muss zwischen 1 und 99 liegen." });
        var text = dto.AftercareText?.Trim();
        if (text is { Length: > MaxAftercareLength }) return BadRequest(new { message = $"Die Pflegehinweise dürfen höchstens {MaxAftercareLength} Zeichen lang sein." });
        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden" });
        service.MinimumAge = dto.MinimumAge;
        service.AftercareText = string.IsNullOrEmpty(text) ? null : text;
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { service.Id, service.MinimumAge, service.AftercareText });
    }
}
