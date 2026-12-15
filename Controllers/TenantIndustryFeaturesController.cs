using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>
/// The studio's own view of its industry extras (Configuration/IndustryFeatures.cs) — the admin
/// menu shows an extra when it applies to the studio's industry and plan ("available"), even if
/// not switched on yet, so the owner can find and switch it on.
/// </summary>
[ApiController]
[Route("api/tenant/industry-features")]
[Authorize]
public class TenantIndustryFeaturesController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public TenantIndustryFeaturesController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        var plan = await RecallGate.GetPlanAsync(_db, tenantId);
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);

        return Ok(new
        {
            industry = industry.ToString(),
            features = IndustryFeatures.All
                .Where(f => f.Industries.Contains(industry))
                .Select(f => new
                {
                    f.Key,
                    f.Label,
                    available = f.PlanAllowed(plan),
                    active = IndustryFeatures.IsActive(f, industry, plan, settings),
                }),
        });
    }
}
