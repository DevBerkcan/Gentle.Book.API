using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>Räume/Liegen verwalten und Leistungen zuordnen; Partnermassage (2 Personen) pro Leistung. Admins only.</summary>
[ApiController]
[Route("api/resources")]
[Authorize]
public class ResourcesController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public ResourcesController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    private async Task<(Guid tenantId, bool rooms, bool partner, IActionResult? deny)> RequireAdminAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, false, false, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (JwtService.GetRole(User) is not ("TenantAdmin" or "SuperAdmin" or "LocationAdmin")) return (tenantId, false, false, Forbid());
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        var rooms = IndustryFeatures.AppliesTo(IndustryFeatures.Resources, industry);
        var partner = IndustryFeatures.AppliesTo(IndustryFeatures.PartnerBooking, industry);
        if (!rooms && !partner) return (tenantId, false, false, NotFound(new { message = "Räume gibt es für Massage-, Beauty- und Physio-Betriebe." }));
        return (tenantId, rooms, partner, null);
    }

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var (tenantId, rooms, partner, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var resources = await _db.Resources.AsNoTracking().Where(r => r.TenantId == tenantId)
            .OrderBy(r => r.DisplayOrder).ThenBy(r => r.Name)
            .Select(r => new { r.Id, r.Name, r.IsActive }).ToListAsync();
        var services = await _db.Services.AsNoTracking().Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Category.DisplayOrder).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, s.IsActive, categoryName = s.Category.Name, s.ResourceIds, s.RequiredStaff }).ToListAsync();
        return Ok(new { roomsAvailable = rooms, partnerAvailable = partner, resources, services });
    }

    public record SaveResourceDto(string Name, bool IsActive = true);

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SaveResourceDto dto)
    {
        var (tenantId, rooms, _, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        if (!rooms) return NotFound(new { message = "Räume gibt es für diese Branche nicht." });
        var name = dto.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return BadRequest(new { message = "Bitte einen Namen angeben (max. 100 Zeichen)." });
        var r = new Resource { TenantId = tenantId, Name = name, IsActive = dto.IsActive,
            DisplayOrder = await _db.Resources.CountAsync(x => x.TenantId == tenantId) };
        _db.Resources.Add(r);
        await _db.SaveChangesAsync();
        return Ok(new { r.Id, r.Name, r.IsActive });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] SaveResourceDto dto)
    {
        var (tenantId, _, _, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var name = dto.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return BadRequest(new { message = "Bitte einen Namen angeben (max. 100 Zeichen)." });
        var r = await _db.Resources.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (r == null) return NotFound();
        r.Name = name;
        r.IsActive = dto.IsActive;
        await _db.SaveChangesAsync();
        return Ok(new { r.Id, r.Name, r.IsActive });
    }

    /// <summary>Deletes a room that was never used; a used one is deactivated instead (bookings keep their reference).</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var (tenantId, _, _, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var r = await _db.Resources.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (r == null) return NotFound();
        var services = await _db.Services.Where(s => s.TenantId == tenantId).ToListAsync();
        foreach (var s in services.Where(s => s.ResourceIds.Contains(id)))
            s.ResourceIds = s.ResourceIds.Where(x => x != id).ToList();
        if (await _db.Bookings.AnyAsync(b => b.ResourceId == id)) r.IsActive = false;
        else _db.Resources.Remove(r);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    public record SetServiceResourcesDto(List<Guid>? ResourceIds, int? RequiredStaff);

    [HttpPut("services/{serviceId:guid}")]
    public async Task<IActionResult> SetService(Guid serviceId, [FromBody] SetServiceResourcesDto dto)
    {
        var (tenantId, rooms, partner, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == serviceId && s.TenantId == tenantId);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden" });

        if (dto.ResourceIds != null && rooms)
        {
            var wanted = dto.ResourceIds.Distinct().ToList();
            service.ResourceIds = await _db.Resources.Where(r => r.TenantId == tenantId && wanted.Contains(r.Id)).Select(r => r.Id).ToListAsync();
        }
        if (dto.RequiredStaff is { } staff)
        {
            if (staff is < 1 or > 2) return BadRequest(new { message = "Eine Leistung braucht 1 oder 2 Personen." });
            if (staff == 2 && !partner) return BadRequest(new { message = "Partnerbehandlungen gibt es nur für Massage." });
            service.RequiredStaff = staff;
        }
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { service.Id, service.ResourceIds, service.RequiredStaff });
    }
}
