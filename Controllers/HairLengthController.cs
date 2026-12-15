using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>Preis & Dauer nach Haarlänge (Friseur). Admin configuration + the public options for the booking page.</summary>
[ApiController]
[Route("api/hair-length")]
public class HairLengthController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public HairLengthController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    private bool IsOwnerOrAdmin => JwtService.GetRole(User) is "TenantAdmin" or "SuperAdmin" or "LocationAdmin";

    /// <summary>Length options per service for the public booking page. enabled=false for non-hairdressers.</summary>
    [HttpGet("public")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublic([FromQuery] string tenantSlug)
    {
        if (string.IsNullOrWhiteSpace(tenantSlug)) return BadRequest();
        var tenant = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Slug == tenantSlug.Trim().ToLower() && t.IsActive)
            .Select(t => new { t.Id, t.IndustryType })
            .FirstOrDefaultAsync();
        if (tenant == null) return NotFound();
        if (!IndustryFeatures.AppliesTo(IndustryFeatures.HairLengthPricing, tenant.IndustryType))
            return Ok(new { enabled = false, services = new Dictionary<Guid, object>() });

        var services = await _db.Services.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenant.Id && s.IsActive && s.HairLengthPricing)
            .ToListAsync();
        return Ok(new { enabled = true, services = services.ToDictionary(s => s.Id, s => HairLengthRules.Options(s)) });
    }

    /// <summary>Same options for logged-in staff (manual booking in the calendar).</summary>
    [HttpGet("options")]
    [Authorize]
    public async Task<IActionResult> GetOptions()
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!await HairLengthRules.IsAvailableAsync(_db, tenantId))
            return Ok(new { enabled = false, services = new Dictionary<Guid, object>() });
        var services = await _db.Services.AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.IsActive && s.HairLengthPricing)
            .ToListAsync();
        return Ok(new { enabled = true, services = services.ToDictionary(s => s.Id, s => HairLengthRules.Options(s)) });
    }

    private async Task<(Guid tenantId, IActionResult? deny)> RequireAdminAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (!IsOwnerOrAdmin) return (tenantId, Forbid());
        if (!await HairLengthRules.IsAvailableAsync(_db, tenantId))
            return (tenantId, NotFound(new { message = "Preis & Dauer nach Haarlänge gibt es nur für Friseure." }));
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
            .Select(s => new
            {
                s.Id, s.Name, s.IsActive, categoryName = s.Category.Name, s.Currency,
                s.Price, s.DurationMinutes, s.HairLengthPricing, s.PriceMedium, s.DurationMedium, s.PriceLong, s.DurationLong,
            })
            .ToListAsync();
        return Ok(services);
    }

    public record SaveHairLengthDto(bool Enabled, decimal? PriceMedium, int? DurationMedium, decimal? PriceLong, int? DurationLong);

    [HttpPut("services/{id:guid}")]
    [Authorize]
    public async Task<IActionResult> SaveService(Guid id, [FromBody] SaveHairLengthDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden" });

        if (dto.PriceMedium is < 0 or > 100000 || dto.PriceLong is < 0 or > 100000)
            return BadRequest(new { message = "Bitte einen gültigen Preis angeben." });
        if (dto.DurationMedium is < 5 or > 720 || dto.DurationLong is < 5 or > 720)
            return BadRequest(new { message = "Die Dauer muss zwischen 5 und 720 Minuten liegen." });
        if (dto.Enabled && dto.PriceMedium == null && dto.DurationMedium == null && dto.PriceLong == null && dto.DurationLong == null)
            return BadRequest(new { message = "Bitte für Mittel oder Lang einen abweichenden Preis oder eine Dauer angeben." });

        service.HairLengthPricing = dto.Enabled;
        service.PriceMedium = dto.PriceMedium;
        service.DurationMedium = dto.DurationMedium;
        service.PriceLong = dto.PriceLong;
        service.DurationLong = dto.DurationLong;
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new
        {
            service.Id, service.HairLengthPricing, service.PriceMedium, service.DurationMedium, service.PriceLong, service.DurationLong,
            options = HairLengthRules.Options(service),
        });
    }
}
