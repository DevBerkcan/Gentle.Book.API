using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>
/// Farbkartei (Friseur, Pro/Agency/Trial — IndustryFeatures.ColorRecords).
/// Roles: TenantAdmin/SuperAdmin/LocationAdmin read and write every customer's formulas (Kundenakte);
/// employees work from their OWN appointments (for-booking), may add formulas there and edit or
/// delete only the ones they created themselves.
/// </summary>
[ApiController]
[Route("api/color-records")]
[Authorize]
public class ColorRecordsController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;

    public ColorRecordsController(GentleBookDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    public static readonly string[] Techniques =
        { "Ansatz", "Komplettfarbe", "Strähnen", "Balayage", "Tönung", "Blondierung", "Gloss / Toner", "Sonstiges" };
    public static readonly string[] NailTechniques =
        { "Gel", "Acryl", "Shellac / UV-Lack", "Nagellack", "Nail Art", "French", "Babyboomer", "Sonstiges" };

    private async Task<(string Industry, string[] Techniques)> KindAsync(Guid tenantId)
    {
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        return industry == IndustryType.Nail ? ("Nail", NailTechniques) : ("Hairdresser", Techniques);
    }

    private string? Role => JwtService.GetRole(User);
    private bool IsAnyAdmin => Role is "TenantAdmin" or "SuperAdmin" or "LocationAdmin";
    private Guid? EmployeeId => JwtService.GetEmployeeId(User);

    private async Task<(Guid tenantId, IActionResult? deny)> RequireFeatureAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (!IsAnyAdmin && EmployeeId == null) return (tenantId, Forbid());

        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        var feature = IndustryFeatures.Get(IndustryFeatures.ColorRecords)!;
        if (!feature.Industries.Contains(industry))
            return (tenantId, NotFound(new { message = "Die Farb- und Design-Kartei gibt es nur für Friseure und Nagelstudios." }));
        var plan = await RecallGate.GetPlanAsync(_db, tenantId);
        if (!feature.PlanAllowed(plan))
            return (tenantId, StatusCode(402, new
            {
                message = "Die Farbkartei ist in den Tarifen Pro und Agency enthalten.",
                feature = IndustryFeatures.ColorRecords,
                upgrade = true,
                currentPlan = PlanLimits.Get(plan).DisplayName,
                requiredPlan = PlanLimits.Get(SubscriptionPlan.Professional).DisplayName,
            }));
        return (tenantId, null);
    }

    /// <summary>Booking visible to the caller: admins any, employees only their own.</summary>
    private async Task<(Booking? booking, IActionResult? deny)> LoadBookingAsync(Guid tenantId, Guid bookingId)
    {
        var booking = await _db.Bookings.Include(b => b.Customer)
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.TenantId == tenantId);
        if (booking == null) return (null, NotFound(new { message = "Termin nicht gefunden" }));
        if (IsAnyAdmin) return (booking, null);
        return EmployeeId != null && booking.EmployeeId == EmployeeId ? (booking, null) : (null, Forbid());
    }

    private static object ToDto(ColorRecord r) => new
    {
        r.Id, r.CustomerId, r.BookingId, r.EmployeeId, r.EmployeeName,
        appliedOn = r.AppliedOn.ToString("yyyy-MM-dd"),
        r.Technique, r.Brand,
        components = r.Components.Select(c => new { c.Shade, c.Amount }),
        r.Developer, r.MixRatio, r.ProcessingMinutes, r.Area, r.BaseShade, r.TargetShade, r.Result, r.Notes,
        r.CreatedAt, r.UpdatedAt,
    };

    private async Task<List<object>> ListForCustomerAsync(Guid tenantId, Guid customerId) =>
        (await _db.ColorRecords.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.CustomerId == customerId)
            .OrderByDescending(r => r.AppliedOn).ThenByDescending(r => r.CreatedAt)
            .Take(50)
            .ToListAsync())
        .Select(ToDto).ToList();

    [HttpGet("customers/{customerId:guid}")]
    public async Task<IActionResult> GetForCustomer(Guid customerId)
    {
        var (tenantId, deny) = await RequireFeatureAsync();
        if (deny != null) return deny;
        if (!IsAnyAdmin) return Forbid();
        if (!await _db.Customers.AnyAsync(c => c.Id == customerId && c.TenantId == tenantId))
            return NotFound(new { message = "Kunde nicht gefunden" });
        var (kind, techniques) = await KindAsync(tenantId);
        return Ok(new { kind, techniques, records = await ListForCustomerAsync(tenantId, customerId) });
    }

    [HttpGet("for-booking/{bookingId:guid}")]
    public async Task<IActionResult> GetForBooking(Guid bookingId)
    {
        var (tenantId, deny) = await RequireFeatureAsync();
        if (deny != null) return deny;
        var (booking, bookingDeny) = await LoadBookingAsync(tenantId, bookingId);
        if (bookingDeny != null) return bookingDeny;
        var (kind, techniques) = await KindAsync(tenantId);
        return Ok(new
        {
            kind,
            techniques,
            customerId = booking!.CustomerId,
            bookingDate = booking.BookingDate.ToString("yyyy-MM-dd"),
            records = await ListForCustomerAsync(tenantId, booking.CustomerId),
        });
    }

    public record ColorComponentDto(string Shade, string? Amount);

    public record SaveColorRecordDto(
        Guid? CustomerId,
        Guid? BookingId,
        string? AppliedOn,
        string Technique,
        string? Brand,
        List<ColorComponentDto>? Components,
        string? Developer,
        string? MixRatio,
        int? ProcessingMinutes,
        string? Area,
        string? BaseShade,
        string? TargetShade,
        string? Result,
        string? Notes);

    private static string? Clean(string? v, int max)
    {
        var t = v?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length > max ? t[..max] : t;
    }

    /// <summary>Validates and copies the editable fields. Returns an error message or null.</summary>
    private static string? Apply(ColorRecord r, SaveColorRecordDto dto, DateOnly defaultDate)
    {
        var technique = Clean(dto.Technique, 50);
        if (technique == null) return "Bitte die Technik angeben.";
        var components = (dto.Components ?? new())
            .Select(c => new ColorComponent { Shade = Clean(c.Shade, 50) ?? "", Amount = Clean(c.Amount, 30) })
            .Where(c => c.Shade.Length > 0)
            .ToList();
        if (components.Count > 10) return "Höchstens 10 Nuancen pro Rezeptur.";
        if (dto.ProcessingMinutes is < 0 or > 300) return "Die Einwirkzeit muss zwischen 0 und 300 Minuten liegen.";

        var appliedOn = defaultDate;
        if (!string.IsNullOrWhiteSpace(dto.AppliedOn))
        {
            if (!DateOnly.TryParse(dto.AppliedOn, out appliedOn)) return "Ungültiges Datum.";
            if (appliedOn > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1)) return "Das Datum darf nicht in der Zukunft liegen.";
        }

        r.AppliedOn = appliedOn;
        r.Technique = technique;
        r.Brand = Clean(dto.Brand, 100);
        r.Components = components;
        r.Developer = Clean(dto.Developer, 30);
        r.MixRatio = Clean(dto.MixRatio, 20);
        r.ProcessingMinutes = dto.ProcessingMinutes;
        r.Area = Clean(dto.Area, 100);
        r.BaseShade = Clean(dto.BaseShade, 100);
        r.TargetShade = Clean(dto.TargetShade, 100);
        r.Result = Clean(dto.Result, 1000);
        r.Notes = Clean(dto.Notes, 1000);
        r.UpdatedAt = DateTime.UtcNow;
        return null;
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SaveColorRecordDto dto)
    {
        var (tenantId, deny) = await RequireFeatureAsync();
        if (deny != null) return deny;

        Guid customerId;
        Guid? bookingId = null;
        Guid? employeeId = EmployeeId;
        var defaultDate = DateOnly.FromDateTime(DateTime.UtcNow);

        if (dto.BookingId is { } bid)
        {
            var (booking, bookingDeny) = await LoadBookingAsync(tenantId, bid);
            if (bookingDeny != null) return bookingDeny;
            customerId = booking!.CustomerId;
            bookingId = booking.Id;
            employeeId ??= booking.EmployeeId;
            defaultDate = booking.BookingDate <= defaultDate ? booking.BookingDate : defaultDate;
        }
        else
        {
            if (!IsAnyAdmin) return BadRequest(new { message = "Bitte die Rezeptur im Termin anlegen." });
            if (dto.CustomerId is not { } cid || !await _db.Customers.AnyAsync(c => c.Id == cid && c.TenantId == tenantId && c.MergedIntoCustomerId == null))
                return NotFound(new { message = "Kunde nicht gefunden" });
            customerId = cid;
        }

        var record = new ColorRecord { TenantId = tenantId, CustomerId = customerId, BookingId = bookingId, EmployeeId = employeeId };
        if (Apply(record, dto, defaultDate) is { } error) return BadRequest(new { message = error });
        if (employeeId is { } eid)
            record.EmployeeName = await _db.Employees.Where(e => e.Id == eid && e.TenantId == tenantId).Select(e => e.Name).FirstOrDefaultAsync();

        _db.ColorRecords.Add(record);
        await _db.SaveChangesAsync();
        return Ok(ToDto(record));
    }

    private async Task<(ColorRecord? record, IActionResult? deny)> LoadOwnAsync(Guid tenantId, Guid id)
    {
        var record = await _db.ColorRecords.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId);
        if (record == null) return (null, NotFound(new { message = "Rezeptur nicht gefunden" }));
        if (IsAnyAdmin) return (record, null);
        return EmployeeId != null && record.EmployeeId == EmployeeId
            ? (record, null)
            : (null, StatusCode(403, new { message = "Sie können nur Ihre eigenen Rezepturen ändern." }));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] SaveColorRecordDto dto)
    {
        var (tenantId, deny) = await RequireFeatureAsync();
        if (deny != null) return deny;
        var (record, recordDeny) = await LoadOwnAsync(tenantId, id);
        if (recordDeny != null) return recordDeny;
        if (Apply(record!, dto, record!.AppliedOn) is { } error) return BadRequest(new { message = error });
        await _db.SaveChangesAsync();
        return Ok(ToDto(record));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var (tenantId, deny) = await RequireFeatureAsync();
        if (deny != null) return deny;
        var (record, recordDeny) = await LoadOwnAsync(tenantId, id);
        if (recordDeny != null) return recordDeny;
        _db.ColorRecords.Remove(record!);
        await _db.SaveChangesAsync();
        return NoContent();
    }
}
