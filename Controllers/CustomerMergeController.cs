// Controllers/CustomerMergeController.cs
// "Kundenkarten zusammenführen" — duplicate detection + merge (see CustomerMergeRules).
// TenantAdmin (incl. SuperAdmin impersonation) only: a merge touches the whole studio's history.
using GentleBook.Api.Data;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GentleBook.Api.Controllers;

[ApiController]
[Route("api/customers")]
[Authorize]
public class CustomerMergeController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenant;
    private readonly AuditService _audit;

    public CustomerMergeController(GentleBookDbContext db, ITenantContext tenant, AuditService audit)
    {
        _db = db;
        _tenant = tenant;
        _audit = audit;
    }

    private bool IsStudioAdmin() => _tenant.TenantId != null && (_tenant.Role == "TenantAdmin" || _tenant.IsSuperAdmin);

    [HttpGet("duplicates")]
    public async Task<IActionResult> GetDuplicates()
    {
        if (!IsStudioAdmin()) return Forbid();
        return Ok(await CustomerMergeRules.FindDuplicatesAsync(_db, _tenant.TenantId!.Value));
    }

    public record MergeCustomerDto(Guid SourceCustomerId);

    [HttpPost("{targetId:guid}/merge")]
    public async Task<IActionResult> Merge(Guid targetId, [FromBody] MergeCustomerDto dto)
    {
        if (!IsStudioAdmin()) return Forbid();
        try
        {
            var result = await CustomerMergeRules.MergeAsync(_db, _tenant.TenantId!.Value, targetId, dto.SourceCustomerId);
            await _audit.LogAsync("customer.merged", "Customer", targetId.ToString(),
                $"Kundenkarte {dto.SourceCustomerId} zusammengeführt in {targetId}: {result.MovedBookings} Termine, {result.MovedPackages} Pakete, {result.MovedVouchers} Gutscheine",
                _tenant.TenantId);
            return Ok(result);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }
}
