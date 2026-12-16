using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>
/// Anfragen mit Referenzbildern (Tattoo — IndustryFeatures.TattooRequests, switched on by the
/// owner). Public: send a request. Staff (admins + artists): read, view images, answer, set status.
/// </summary>
[ApiController]
[Route("api/requests")]
public class BookingRequestsController : ControllerBase
{
    public static readonly string[] Statuses = { "New", "Answered", "Accepted", "Declined", "Archived" };

    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly BookingRequestStorage _storage;
    private readonly IBackgroundJobClient _jobs;

    public BookingRequestsController(GentleBookDbContext db, ITenantContext tenantContext, BookingRequestStorage storage, IBackgroundJobClient jobs)
    {
        _db = db;
        _tenantContext = tenantContext;
        _storage = storage;
        _jobs = jobs;
    }

    private async Task<(Guid? TenantId, bool Enabled)> PublicTenantAsync(string slug)
    {
        var t = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Slug == slug.Trim().ToLower() && x.IsActive).Select(x => new { x.Id, x.IndustryType }).FirstOrDefaultAsync();
        if (t == null) return (null, false);
        var on = await _db.TenantSettings.IgnoreQueryFilters().Where(s => s.TenantId == t.Id).Select(s => s.RequestsEnabled).FirstOrDefaultAsync();
        return (t.Id, on && IndustryFeatures.AppliesTo(IndustryFeatures.TattooRequests, t.IndustryType));
    }

    [HttpGet("public/{slug}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublic(string slug)
    {
        var (tenantId, enabled) = await PublicTenantAsync(slug);
        if (tenantId == null) return NotFound();
        if (!enabled) return Ok(new { enabled = false });
        var studioName = await _db.TenantSettings.IgnoreQueryFilters().Where(s => s.TenantId == tenantId).Select(s => s.CompanyName).FirstOrDefaultAsync();
        var artists = await _db.Employees.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.IsActive).OrderBy(e => e.Name).Select(e => new { e.Id, e.Name }).ToListAsync();
        return Ok(new { enabled = true, studioName, artists, maxFiles = BookingRequestStorage.MaxFiles, maxMb = BookingRequestStorage.MaxBytesPerFile / 1024 / 1024 });
    }

    private static string? Clean(string? v, int max)
    {
        var t = v?.Trim();
        return string.IsNullOrEmpty(t) ? null : t.Length > max ? t[..max] : t;
    }

    [HttpPost("public/{slug}")]
    [AllowAnonymous]
    [RequestSizeLimit(BookingRequestStorage.MaxFiles * BookingRequestStorage.MaxBytesPerFile + 1024 * 1024)]
    public async Task<IActionResult> Create(string slug,
        [FromForm] string name, [FromForm] string email, [FromForm] string? phone, [FromForm] string description,
        [FromForm] string? placement, [FromForm] string? size, [FromForm] string? style, [FromForm] Guid? preferredEmployeeId,
        [FromForm] bool ageConfirmed, [FromForm] List<IFormFile>? images)
    {
        var (tenantId, enabled) = await PublicTenantAsync(slug);
        if (tenantId == null) return NotFound();
        if (!enabled) return BadRequest(new { message = "Dieses Studio nimmt gerade keine Anfragen an." });

        var cleanName = Clean(name, 200);
        var cleanEmail = Clean(email, 255);
        var cleanDescription = Clean(description, 4000);
        if (cleanName == null || cleanEmail == null || !cleanEmail.Contains('@') || cleanDescription == null)
            return BadRequest(new { message = "Bitte Name, E-Mail und eine Beschreibung deiner Idee angeben." });
        if (!ageConfirmed) return BadRequest(new { message = "Bitte bestätige, dass du mindestens 18 Jahre alt bist." });

        var files = images ?? new();
        if (files.Count > BookingRequestStorage.MaxFiles) return BadRequest(new { message = $"Bitte höchstens {BookingRequestStorage.MaxFiles} Bilder hochladen." });
        foreach (var f in files)
        {
            if (!BookingRequestStorage.AllowedTypes.ContainsKey(f.ContentType.ToLowerInvariant()))
                return BadRequest(new { message = "Bitte nur JPG-, PNG- oder WebP-Bilder hochladen." });
            if (f.Length == 0 || f.Length > BookingRequestStorage.MaxBytesPerFile)
                return BadRequest(new { message = $"Ein Bild darf höchstens {BookingRequestStorage.MaxBytesPerFile / 1024 / 1024} MB groß sein." });
        }

        // Simple abuse guard: at most 3 open requests per email and studio per day.
        var since = DateTime.UtcNow.AddDays(-1);
        if (await _db.BookingRequests.IgnoreQueryFilters().CountAsync(r => r.TenantId == tenantId && r.Email == cleanEmail && r.CreatedAt >= since) >= 3)
            return Conflict(new { message = "Du hast heute schon mehrere Anfragen geschickt. Das Studio meldet sich bei dir." });

        if (preferredEmployeeId is { } pid && !await _db.Employees.IgnoreQueryFilters().AnyAsync(e => e.Id == pid && e.TenantId == tenantId && e.IsActive))
            preferredEmployeeId = null;

        var request = new BookingRequest
        {
            TenantId = tenantId.Value, Name = cleanName, Email = cleanEmail, Phone = Clean(phone, 50), Description = cleanDescription,
            Placement = Clean(placement, 200), Size = Clean(size, 100), Style = Clean(style, 100), PreferredEmployeeId = preferredEmployeeId,
            AgeConfirmedAt = DateTime.UtcNow,
        };
        try
        {
            foreach (var f in files)
            {
                await using var stream = f.OpenReadStream();
                request.ImageFiles.Add(await _storage.SaveAsync(request.TenantId, request.Id, stream, BookingRequestStorage.AllowedTypes[f.ContentType.ToLowerInvariant()], HttpContext.RequestAborted));
            }
        }
        catch (IOException)
        {
            _storage.DeleteRequestFiles(request.TenantId, request.Id);
            return StatusCode(500, new { message = "Die Bilder konnten nicht gespeichert werden. Bitte versuche es erneut." });
        }

        _db.BookingRequests.Add(request);
        await _db.SaveChangesAsync();
        var requestId = request.Id;
        _jobs.Enqueue<EmailService>(s => s.SendBookingRequestReceivedAsync(requestId));
        return Ok(new { id = request.Id });
    }

    // ── Staff ─────────────────────────────────────────────────────

    private string? Role => JwtService.GetRole(User);
    private bool IsOwner => Role is "TenantAdmin" or "SuperAdmin";
    private bool IsAdmin => IsOwner || Role == "LocationAdmin";
    private bool IsStaff => IsAdmin || Role == "Employee";

    private async Task<(Guid tenantId, IActionResult? deny)> RequireStaffAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (!IsStaff) return (tenantId, Forbid());
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        if (!IndustryFeatures.AppliesTo(IndustryFeatures.TattooRequests, industry))
            return (tenantId, NotFound(new { message = "Anfragen gibt es nur für Tattoostudios." }));
        return (tenantId, null);
    }

    [HttpGet("settings")]
    [Authorize]
    public async Task<IActionResult> GetSettings()
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        var slug = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Slug).FirstOrDefaultAsync();
        var on = await _db.TenantSettings.Where(s => s.TenantId == tenantId).Select(s => s.RequestsEnabled).FirstOrDefaultAsync();
        return Ok(new { enabled = on, canToggle = IsOwner, slug });
    }

    public record RequestSettingsDto(bool Enabled);

    [HttpPut("settings")]
    [Authorize]
    public async Task<IActionResult> UpdateSettings([FromBody] RequestSettingsDto dto)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        if (!IsOwner) return Forbid();
        var settings = await _db.TenantSettings.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (settings == null) return NotFound();
        settings.RequestsEnabled = dto.Enabled;
        settings.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetSettings();
    }

    private object ToDto(BookingRequest r, IReadOnlyDictionary<Guid, string> employees) => new
    {
        r.Id, r.Name, r.Email, r.Phone, r.Description, r.Placement, r.Size, r.Style, r.Status, r.Reply, r.PriceFrom, r.PriceTo,
        r.CreatedAt, r.AnsweredAt,
        preferredEmployee = r.PreferredEmployeeId is { } id && employees.TryGetValue(id, out var n) ? n : null,
        images = r.ImageFiles,
    };

    [HttpGet]
    [Authorize]
    public async Task<IActionResult> List([FromQuery] string? status)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        var q = _db.BookingRequests.AsNoTracking().Where(r => r.TenantId == tenantId);
        q = string.IsNullOrWhiteSpace(status) || status == "open"
            ? q.Where(r => r.Status == "New" || r.Status == "Answered")
            : status == "all" ? q : q.Where(r => r.Status == status);
        var list = await q.OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync();
        var employees = await _db.Employees.AsNoTracking().Where(e => e.TenantId == tenantId).ToDictionaryAsync(e => e.Id, e => e.Name);
        var newCount = await _db.BookingRequests.CountAsync(r => r.TenantId == tenantId && r.Status == "New");
        return Ok(new { newCount, items = list.Select(r => ToDto(r, employees)) });
    }

    [HttpGet("{id:guid}/images/{file}")]
    [Authorize]
    public async Task<IActionResult> GetImage(Guid id, string file)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        var r = await _db.BookingRequests.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (r == null) return NotFound();
        var path = _storage.PathFor(r, file);
        if (path == null) return NotFound();
        var contentType = BookingRequestStorage.AllowedTypes.FirstOrDefault(t => path.EndsWith(t.Value, StringComparison.OrdinalIgnoreCase)).Key ?? "application/octet-stream";
        Response.Headers.CacheControl = "private, no-store";
        return PhysicalFile(path, contentType);
    }

    public record ReplyDto(string Reply, decimal? PriceFrom, decimal? PriceTo, bool IncludeBookingLink);

    [HttpPost("{id:guid}/reply")]
    [Authorize]
    public async Task<IActionResult> Reply(Guid id, [FromBody] ReplyDto dto)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        var text = Clean(dto.Reply, 4000);
        if (text == null) return BadRequest(new { message = "Bitte eine Antwort schreiben." });
        if (dto.PriceFrom is < 0 || dto.PriceTo is < 0 || (dto.PriceFrom is { } a && dto.PriceTo is { } b && b < a))
            return BadRequest(new { message = "Bitte einen gültigen Preisrahmen angeben." });
        var r = await _db.BookingRequests.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (r == null) return NotFound();
        r.Reply = text;
        r.PriceFrom = dto.PriceFrom;
        r.PriceTo = dto.PriceTo;
        r.Status = "Answered";
        r.AnsweredAt = DateTime.UtcNow;
        r.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        var requestId = r.Id;
        var withLink = dto.IncludeBookingLink;
        _jobs.Enqueue<EmailService>(s => s.SendBookingRequestReplyAsync(requestId, withLink));
        return Ok(new { r.Id, r.Status });
    }

    public record RequestStatusDto(string Status);

    [HttpPut("{id:guid}/status")]
    [Authorize]
    public async Task<IActionResult> SetStatus(Guid id, [FromBody] RequestStatusDto dto)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        if (!Statuses.Contains(dto.Status)) return BadRequest(new { message = "Unbekannter Status." });
        var r = await _db.BookingRequests.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (r == null) return NotFound();
        r.Status = dto.Status;
        r.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { r.Id, r.Status });
    }

    [HttpDelete("{id:guid}")]
    [Authorize]
    public async Task<IActionResult> Delete(Guid id)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        if (!IsAdmin) return Forbid();
        var count = await _storage.DeleteRequestsAsync(_db, _db.BookingRequests.Where(x => x.Id == id && x.TenantId == tenantId));
        return count == 0 ? NotFound() : NoContent();
    }
}
