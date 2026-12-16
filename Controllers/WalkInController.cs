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
/// Walk-in-Warteschlange (Barbershop — IndustryFeatures.WalkIn, switched on by the owner).
/// Public: join today's list and follow the ticket. Staff (admins and barbers): call up, finish,
/// remove, add walk-ins at the counter.
/// </summary>
[ApiController]
[Route("api/walk-in")]
public class WalkInController : ControllerBase
{
    public const int MaxWaiting = 40;
    public const int DefaultMinutes = 30;

    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly IBackgroundJobClient _jobs;

    public WalkInController(GentleBookDbContext db, ITenantContext tenantContext, IBackgroundJobClient jobs)
    {
        _db = db;
        _tenantContext = tenantContext;
        _jobs = jobs;
    }

    // ── Rules ─────────────────────────────────────────────────────

    private static DateTime TodayStartUtc()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).Date;
        return TimeZoneInfo.ConvertTimeToUtc(local, tz);
    }

    private async Task<(bool Enabled, string? Reason)> StatusAsync(Guid tenantId)
    {
        var industry = await _db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        if (!IndustryFeatures.AppliesTo(IndustryFeatures.WalkIn, industry)) return (false, "Die Walk-in-Liste gibt es nur für Barbershops.");
        var on = await _db.TenantSettings.IgnoreQueryFilters().Where(s => s.TenantId == tenantId).Select(s => s.WalkInEnabled).FirstOrDefaultAsync();
        return on ? (true, null) : (false, "Die Walk-in-Liste ist ausgeschaltet.");
    }

    private async Task<bool> IsOpenNowAsync(Guid tenantId)
    {
        var (today, now) = CustomerMarketingRules.StudioNow();
        var hours = await _db.BusinessHours.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(h => h.TenantId == tenantId && h.DayOfWeek == today.DayOfWeek);
        return hours != null && hours.IsOpen && now >= hours.OpenTime && now < hours.CloseTime;
    }

    /// <summary>Today's waiting list in order with the estimated wait per entry, plus the wait for someone joining now.</summary>
    private async Task<(List<(WalkInEntry Entry, int Position, int EstimatedMinutes)> Queue, int NextWaitMinutes)> QueueAsync(Guid tenantId)
    {
        var since = TodayStartUtc();
        var waiting = await _db.WalkInEntries.IgnoreQueryFilters()
            .Where(w => w.TenantId == tenantId && w.CreatedAt >= since && w.Status == "Waiting")
            .OrderBy(w => w.CreatedAt)
            .ToListAsync();
        var durations = await _db.Services.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .ToDictionaryAsync(s => s.Id, s => s.DurationMinutes);
        var staff = Math.Max(1, await _db.Employees.IgnoreQueryFilters().CountAsync(e => e.TenantId == tenantId && e.IsActive));
        return (EstimateWaits(waiting, durations, staff, out var next), next);
    }

    /// <summary>
    /// Wait estimate: the minutes of everyone ahead, shared by the active barbers. Simple on purpose —
    /// it is a guide for the customer, not a promise. Separate for tests.
    /// </summary>
    public static List<(WalkInEntry Entry, int Position, int EstimatedMinutes)> EstimateWaits(
        IReadOnlyList<WalkInEntry> waitingInOrder, IReadOnlyDictionary<Guid, int> durations, int staff, out int nextWaitMinutes)
    {
        var result = new List<(WalkInEntry, int, int)>();
        var minutesAhead = 0;
        for (var i = 0; i < waitingInOrder.Count; i++)
        {
            result.Add((waitingInOrder[i], i + 1, (int)Math.Ceiling(minutesAhead / (double)staff)));
            minutesAhead += waitingInOrder[i].ServiceId is { } sid && durations.TryGetValue(sid, out var d) ? d : DefaultMinutes;
        }
        nextWaitMinutes = (int)Math.Ceiling(minutesAhead / (double)Math.Max(1, staff));
        return result;
    }

    private static string NewToken() => CustomerMarketingRules.NewToken();

    // ── Public ────────────────────────────────────────────────────

    private async Task<Guid?> TenantBySlugAsync(string slug) =>
        await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Slug == slug.Trim().ToLower() && t.IsActive).Select(t => (Guid?)t.Id).FirstOrDefaultAsync();

    [HttpGet("{slug}/status")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublicStatus(string slug)
    {
        if (await TenantBySlugAsync(slug) is not { } tenantId) return NotFound();
        var (enabled, _) = await StatusAsync(tenantId);
        if (!enabled) return Ok(new { enabled = false });
        var queue = await QueueAsync(tenantId);
        var services = await _db.Services.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.IsActive)
            .OrderBy(s => s.DisplayOrder).Select(s => new { s.Id, s.Name, s.DurationMinutes })
            .ToListAsync();
        var studioName = await _db.TenantSettings.IgnoreQueryFilters().Where(s => s.TenantId == tenantId).Select(s => s.CompanyName).FirstOrDefaultAsync();
        return Ok(new
        {
            enabled = true,
            open = await IsOpenNowAsync(tenantId),
            studioName,
            waiting = queue.Queue.Count,
            estimatedMinutes = queue.NextWaitMinutes,
            services,
        });
    }

    public record JoinDto(string Name, string? Phone, string? Email, Guid? ServiceId);

    private static string? Clean(string? v, int max)
    {
        var t = v?.Trim();
        return string.IsNullOrEmpty(t) ? null : t.Length > max ? t[..max] : t;
    }

    private async Task<(WalkInEntry? Entry, IActionResult? Error)> AddAsync(Guid tenantId, JoinDto dto, string source)
    {
        var name = Clean(dto.Name, 100);
        if (name == null) return (null, BadRequest(new { message = "Bitte einen Namen angeben." }));
        var email = Clean(dto.Email, 255);
        if (email != null && !email.Contains('@')) return (null, BadRequest(new { message = "Bitte eine gültige E-Mail-Adresse angeben." }));
        if (dto.ServiceId is { } sid && !await _db.Services.IgnoreQueryFilters().AnyAsync(s => s.Id == sid && s.TenantId == tenantId && s.IsActive))
            return (null, BadRequest(new { message = "Leistung nicht gefunden." }));
        var since = TodayStartUtc();
        if (await _db.WalkInEntries.IgnoreQueryFilters().CountAsync(w => w.TenantId == tenantId && w.CreatedAt >= since && w.Status == "Waiting") >= MaxWaiting)
            return (null, Conflict(new { message = "Die Warteliste ist gerade voll. Bitte später noch einmal versuchen." }));

        var entry = new WalkInEntry
        {
            TenantId = tenantId, Name = name, Phone = Clean(dto.Phone, 50), Email = email, ServiceId = dto.ServiceId,
            Token = NewToken(), Source = source,
        };
        _db.WalkInEntries.Add(entry);
        await _db.SaveChangesAsync();
        return (entry, null);
    }

    [HttpPost("{slug}/join")]
    [AllowAnonymous]
    public async Task<IActionResult> Join(string slug, [FromBody] JoinDto dto)
    {
        if (await TenantBySlugAsync(slug) is not { } tenantId) return NotFound();
        var (enabled, reason) = await StatusAsync(tenantId);
        if (!enabled) return BadRequest(new { message = reason });
        if (!await IsOpenNowAsync(tenantId)) return BadRequest(new { message = "Der Laden ist gerade geschlossen – die Walk-in-Liste ist nur während der Öffnungszeiten offen." });
        var (entry, error) = await AddAsync(tenantId, dto, "Online");
        if (error != null) return error;
        return Ok(new { token = entry!.Token });
    }

    [HttpGet("ticket/{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetTicket(string token)
    {
        var entry = await _db.WalkInEntries.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(w => w.Token == token);
        if (entry == null) return NotFound(new { message = "Dieses Ticket gibt es nicht (mehr)." });
        var studioName = await _db.TenantSettings.IgnoreQueryFilters().Where(s => s.TenantId == entry.TenantId).Select(s => s.CompanyName).FirstOrDefaultAsync();
        var (queue, _) = await QueueAsync(entry.TenantId);
        var mine = queue.FirstOrDefault(q => q.Entry.Id == entry.Id);
        return Ok(new
        {
            studioName,
            name = entry.Name,
            status = entry.Status,
            position = entry.Status == "Waiting" ? mine.Position : 0,
            estimatedMinutes = entry.Status == "Waiting" ? mine.EstimatedMinutes : 0,
            createdAt = entry.CreatedAt,
        });
    }

    [HttpPost("ticket/{token}/leave")]
    [AllowAnonymous]
    public async Task<IActionResult> Leave(string token)
    {
        var entry = await _db.WalkInEntries.IgnoreQueryFilters().FirstOrDefaultAsync(w => w.Token == token);
        if (entry == null) return NotFound();
        if (entry.Status is "Waiting" or "Called")
        {
            entry.Status = "Left";
            entry.FinishedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        return Ok(new { status = entry.Status });
    }

    // ── Staff ─────────────────────────────────────────────────────

    private string? Role => JwtService.GetRole(User);
    private bool IsOwner => Role is "TenantAdmin" or "SuperAdmin";
    private bool IsStaff => IsOwner || Role is "LocationAdmin" or "Employee";

    [HttpGet("settings")]
    [Authorize]
    public async Task<IActionResult> GetSettings()
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsStaff) return Forbid();
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        var slug = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Slug).FirstOrDefaultAsync();
        var on = await _db.TenantSettings.Where(s => s.TenantId == tenantId).Select(s => s.WalkInEnabled).FirstOrDefaultAsync();
        return Ok(new { available = IndustryFeatures.AppliesTo(IndustryFeatures.WalkIn, industry), enabled = on, canToggle = IsOwner, slug });
    }

    public record WalkInSettingsDto(bool Enabled);

    [HttpPut("settings")]
    [Authorize]
    public async Task<IActionResult> UpdateSettings([FromBody] WalkInSettingsDto dto)
    {
        if (_tenantContext.TenantId is not { } tenantId) return Unauthorized(new { message = "Kein Tenant im Token" });
        if (!IsOwner) return Forbid();
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        if (!IndustryFeatures.AppliesTo(IndustryFeatures.WalkIn, industry)) return NotFound(new { message = "Die Walk-in-Liste gibt es nur für Barbershops." });
        var settings = await _db.TenantSettings.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (settings == null) return NotFound();
        settings.WalkInEnabled = dto.Enabled;
        settings.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetSettings();
    }

    private async Task<(Guid tenantId, IActionResult? deny)> RequireStaffAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (!IsStaff) return (tenantId, Forbid());
        var (enabled, reason) = await StatusAsync(tenantId);
        return enabled ? (tenantId, null) : (tenantId, Conflict(new { message = reason }));
    }

    [HttpGet("queue")]
    [Authorize]
    public async Task<IActionResult> GetQueue()
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        var since = TodayStartUtc();
        var (queue, _) = await QueueAsync(tenantId);
        var called = await _db.WalkInEntries.AsNoTracking()
            .Where(w => w.TenantId == tenantId && w.CreatedAt >= since && w.Status == "Called")
            .OrderBy(w => w.CalledAt).ToListAsync();
        var doneToday = await _db.WalkInEntries.CountAsync(w => w.TenantId == tenantId && w.CreatedAt >= since && w.Status == "Done");
        var serviceNames = await _db.Services.AsNoTracking().Where(s => s.TenantId == tenantId).ToDictionaryAsync(s => s.Id, s => s.Name);
        object Dto(WalkInEntry w, int position, int minutes) => new
        {
            w.Id, w.Name, w.Phone, w.Source, w.Status, w.CreatedAt, w.CalledAt, position, estimatedMinutes = minutes,
            serviceName = w.ServiceId is { } sid && serviceNames.TryGetValue(sid, out var n) ? n : null,
        };
        return Ok(new
        {
            waiting = queue.Select(q => Dto(q.Entry, q.Position, q.EstimatedMinutes)),
            called = called.Select(w => Dto(w, 0, 0)),
            doneToday,
        });
    }

    [HttpPost("queue")]
    [Authorize]
    public async Task<IActionResult> AddAtCounter([FromBody] JoinDto dto)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        var (entry, error) = await AddAsync(tenantId, dto, "Laden");
        if (error != null) return error;
        return Ok(new { entry!.Id, entry.Token });
    }

    public record SetStatusDto(string Status);

    [HttpPut("queue/{id:guid}/status")]
    [Authorize]
    public async Task<IActionResult> SetStatus(Guid id, [FromBody] SetStatusDto dto)
    {
        var (tenantId, deny) = await RequireStaffAsync();
        if (deny != null) return deny;
        if (dto.Status is not ("Waiting" or "Called" or "Done" or "Left")) return BadRequest(new { message = "Unbekannter Status." });
        var entry = await _db.WalkInEntries.FirstOrDefaultAsync(w => w.Id == id && w.TenantId == tenantId);
        if (entry == null) return NotFound(new { message = "Eintrag nicht gefunden" });

        var wasCalled = entry.Status == "Called";
        entry.Status = dto.Status;
        if (dto.Status == "Called") entry.CalledAt = DateTime.UtcNow;
        if (dto.Status is "Done" or "Left") entry.FinishedAt = DateTime.UtcNow;
        if (dto.Status == "Waiting") { entry.CalledAt = null; entry.FinishedAt = null; }
        await _db.SaveChangesAsync();

        if (dto.Status == "Called" && !wasCalled && !string.IsNullOrWhiteSpace(entry.Email))
        {
            var entryId = entry.Id;
            _jobs.Enqueue<EmailService>(s => s.SendWalkInCalledAsync(entryId));
        }
        return Ok(new { entry.Id, entry.Status });
    }
}
