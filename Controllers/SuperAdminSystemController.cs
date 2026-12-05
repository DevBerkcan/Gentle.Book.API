// Controllers/SuperAdminSystemController.cs
// SuperAdmin "Systemfehler": recent unhandled API errors since the last app start (ApiErrorMonitor).
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GentleBook.Api.Controllers;

[ApiController]
[Route("api/superadmin/system")]
[Authorize]
public class SuperAdminSystemController : ControllerBase
{
    private readonly ApiErrorMonitor _monitor;
    // Errors are kept in memory, so the list covers the time since the current process started.
    private static readonly DateTime StartedAt = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();

    public SuperAdminSystemController(ApiErrorMonitor monitor) => _monitor = monitor;

    [HttpGet("errors")]
    public IActionResult GetErrors()
    {
        if (!JwtService.IsSuperAdmin(User)) return Forbid();
        return Ok(new
        {
            since = StartedAt,
            recent = _monitor.Recent(),
            signatures = _monitor.Signatures(),
        });
    }
}
