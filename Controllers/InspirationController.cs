using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>
/// Inspirationsfoto bei der Buchung (Nails — IndustryFeatures.InspirationPhotos). The customer can
/// add up to 3 photos right after booking online (within 60 minutes, from the confirmation page);
/// staff see them in the appointment. Images are private and removed 30 days after the appointment.
/// </summary>
[ApiController]
[Route("api/inspiration")]
public class InspirationController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly InspirationImageStorage _storage;

    public InspirationController(GentleBookDbContext db, ITenantContext tenantContext, InspirationImageStorage storage)
    {
        _db = db;
        _tenantContext = tenantContext;
        _storage = storage;
    }

    private async Task<bool> EnabledAsync(Guid tenantId)
    {
        var industry = await _db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        return IndustryFeatures.AppliesTo(IndustryFeatures.InspirationPhotos, industry);
    }

    /// <summary>Whether the confirmation page of this booking may offer the upload.</summary>
    [HttpGet("public/{bookingId:guid}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublic(Guid bookingId)
    {
        var b = await _db.Bookings.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == bookingId);
        if (b == null) return NotFound();
        var open = await EnabledAsync(b.TenantId) && b.Status != BookingStatus.Cancelled
                   && b.CreatedAt > DateTime.UtcNow.AddMinutes(-InspirationImageStorage.UploadWindowMinutes)
                   && b.InspirationImages.Count < InspirationImageStorage.MaxFiles;
        return Ok(new { canUpload = open, uploaded = b.InspirationImages.Count, maxFiles = InspirationImageStorage.MaxFiles });
    }

    [HttpPost("public/{bookingId:guid}")]
    [AllowAnonymous]
    [RequestSizeLimit(InspirationImageStorage.MaxFiles * InspirationImageStorage.MaxBytesPerFile + 1024 * 1024)]
    public async Task<IActionResult> Upload(Guid bookingId, [FromForm] List<IFormFile>? images)
    {
        var b = await _db.Bookings.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == bookingId);
        if (b == null) return NotFound();
        if (!await EnabledAsync(b.TenantId) || b.Status == BookingStatus.Cancelled)
            return BadRequest(new { message = "Für diesen Termin können keine Bilder hochgeladen werden." });
        if (b.CreatedAt <= DateTime.UtcNow.AddMinutes(-InspirationImageStorage.UploadWindowMinutes))
            return BadRequest(new { message = "Bilder können nur direkt nach der Buchung hochgeladen werden. Bring sie gern zum Termin mit." });
        var files = images ?? new();
        if (files.Count == 0) return BadRequest(new { message = "Bitte ein Bild auswählen." });
        if (b.InspirationImages.Count + files.Count > InspirationImageStorage.MaxFiles)
            return BadRequest(new { message = $"Insgesamt höchstens {InspirationImageStorage.MaxFiles} Bilder." });
        foreach (var f in files)
        {
            if (!BookingRequestStorage.AllowedTypes.ContainsKey(f.ContentType.ToLowerInvariant()))
                return BadRequest(new { message = "Bitte nur JPG-, PNG- oder WebP-Bilder hochladen." });
            if (f.Length == 0 || f.Length > InspirationImageStorage.MaxBytesPerFile)
                return BadRequest(new { message = $"Ein Bild darf höchstens {InspirationImageStorage.MaxBytesPerFile / 1024 / 1024} MB groß sein." });
        }

        var names = new List<string>(b.InspirationImages);
        foreach (var f in files)
        {
            await using var stream = f.OpenReadStream();
            names.Add(await _storage.SaveAsync(b.TenantId, b.Id, stream, BookingRequestStorage.AllowedTypes[f.ContentType.ToLowerInvariant()], HttpContext.RequestAborted));
        }
        b.InspirationImages = names;
        b.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { uploaded = names.Count });
    }

    // ── Staff ─────────────────────────────────────────────────────

    private async Task<(Booking? b, IActionResult? deny)> LoadForStaffAsync(Guid bookingId)
    {
        if (_tenantContext.TenantId is not { } tenantId) return (null, Unauthorized(new { message = "Kein Tenant im Token" }));
        var role = JwtService.GetRole(User);
        var b = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == bookingId && x.TenantId == tenantId);
        if (b == null) return (null, NotFound());
        if (role is "TenantAdmin" or "SuperAdmin" or "LocationAdmin") return (b, null);
        var employeeId = JwtService.GetEmployeeId(User);
        return employeeId != null && b.EmployeeId == employeeId ? (b, null) : (null, Forbid());
    }

    [HttpGet("{bookingId:guid}")]
    [Authorize]
    public async Task<IActionResult> List(Guid bookingId)
    {
        var (b, deny) = await LoadForStaffAsync(bookingId);
        if (deny != null) return deny;
        return Ok(new { images = b!.InspirationImages });
    }

    [HttpGet("{bookingId:guid}/{file}")]
    [Authorize]
    public async Task<IActionResult> GetImage(Guid bookingId, string file)
    {
        var (b, deny) = await LoadForStaffAsync(bookingId);
        if (deny != null) return deny;
        var path = _storage.PathFor(b!, file);
        if (path == null) return NotFound();
        var contentType = BookingRequestStorage.AllowedTypes.FirstOrDefault(t => path.EndsWith(t.Value, StringComparison.OrdinalIgnoreCase)).Key ?? "application/octet-stream";
        Response.Headers.CacheControl = "private, no-store";
        return PhysicalFile(path, contentType);
    }
}
