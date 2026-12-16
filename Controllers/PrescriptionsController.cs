using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

/// <summary>
/// Verordnungen & Serientermine (Physio — IndustryFeatures.Prescriptions). Admins (TenantAdmin,
/// LocationAdmin) manage prescriptions per patient and book a series of appointments in one step.
/// </summary>
[ApiController]
[Route("api/prescriptions")]
[Authorize]
public class PrescriptionsController : ControllerBase
{
    public static readonly string[] PayerTypes = { "Kasse", "Privat", "BG", "Selbstzahler" };
    public static readonly string[] InsuranceTypes = { "Gesetzlich", "Privat", "Selbstzahler" };
    public const int StartByDefaultDays = 28;
    public const int MaxSeriesCount = 30;

    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly AvailabilityService _availability;

    public PrescriptionsController(GentleBookDbContext db, ITenantContext tenantContext, AvailabilityService availability)
    {
        _db = db;
        _tenantContext = tenantContext;
        _availability = availability;
    }

    private async Task<(Guid tenantId, IActionResult? deny)> RequireAdminAsync()
    {
        if (_tenantContext.TenantId is not { } tenantId) return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (JwtService.GetRole(User) is not ("TenantAdmin" or "SuperAdmin" or "LocationAdmin")) return (tenantId, Forbid());
        var industry = await _db.Tenants.Where(t => t.Id == tenantId).Select(t => t.IndustryType).FirstOrDefaultAsync();
        if (!IndustryFeatures.AppliesTo(IndustryFeatures.Prescriptions, industry))
            return (tenantId, NotFound(new { message = "Verordnungen gibt es nur für Physiotherapie-Praxen." }));
        return (tenantId, null);
    }

    private static bool Counts(BookingStatus s) => s is not (BookingStatus.Cancelled or BookingStatus.NoShow);

    private async Task<object> ToDtoAsync(Prescription p, DateOnly today)
    {
        var bookings = await _db.Bookings.AsNoTracking()
            .Where(b => b.PrescriptionId == p.Id)
            .OrderBy(b => b.BookingDate).ThenBy(b => b.StartTime)
            .Select(b => new { b.Id, b.BookingDate, b.StartTime, b.Status })
            .ToListAsync();
        var counting = bookings.Where(b => Counts(b.Status)).ToList();
        var used = counting.Count;
        var completed = counting.Count(b => b.Status == BookingStatus.Completed);
        var first = counting.FirstOrDefault();

        var warnings = new List<string>();
        if (p.ClosedAt == null)
        {
            if (p.StartBy is { } startBy && (first == null ? today > startBy : first.BookingDate > startBy))
                warnings.Add($"Behandlungsbeginn bis {startBy:dd.MM.yyyy} verpasst");
            if (used > p.Units) warnings.Add("Mehr Termine als verordnete Einheiten");
        }

        return new
        {
            p.Id, p.CustomerId,
            issuedOn = p.IssuedOn.ToString("yyyy-MM-dd"),
            startBy = p.StartBy?.ToString("yyyy-MM-dd"),
            p.Physician, p.Remedy, p.ServiceId, p.Units, p.Frequency, p.PayerType, p.Notes, p.ClosedAt,
            used, completed, remaining = Math.Max(0, p.Units - used),
            warnings,
            appointments = bookings.Select(b => new { b.Id, date = b.BookingDate.ToString("yyyy-MM-dd"), startTime = b.StartTime.ToString("HH:mm"), status = b.Status.ToString() }),
        };
    }

    [HttpGet("customers/{customerId:guid}")]
    public async Task<IActionResult> GetForCustomer(Guid customerId)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId && c.TenantId == tenantId);
        if (customer == null) return NotFound(new { message = "Patient nicht gefunden" });

        var (today, _) = CustomerMarketingRules.StudioNow();
        var list = await _db.Prescriptions.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.CustomerId == customerId)
            .OrderBy(p => p.ClosedAt != null).ThenByDescending(p => p.IssuedOn)
            .ToListAsync();
        var dtos = new List<object>();
        foreach (var p in list) dtos.Add(await ToDtoAsync(p, today));
        return Ok(new { insuranceType = customer.InsuranceType, insuranceTypes = InsuranceTypes, payerTypes = PayerTypes, prescriptions = dtos });
    }

    public record SetInsuranceDto(string? InsuranceType);

    [HttpPut("customers/{customerId:guid}/insurance")]
    public async Task<IActionResult> SetInsurance(Guid customerId, [FromBody] SetInsuranceDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        if (dto.InsuranceType != null && !InsuranceTypes.Contains(dto.InsuranceType)) return BadRequest(new { message = "Unbekannte Versicherungsart." });
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == customerId && c.TenantId == tenantId);
        if (customer == null) return NotFound(new { message = "Patient nicht gefunden" });
        customer.InsuranceType = dto.InsuranceType;
        customer.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { insuranceType = customer.InsuranceType });
    }

    public record SavePrescriptionDto(Guid CustomerId, string IssuedOn, string? StartBy, string? Physician, string Remedy,
        Guid? ServiceId, int Units, string? Frequency, string PayerType, string? Notes);

    private static string? Clean(string? v, int max)
    {
        var t = v?.Trim();
        return string.IsNullOrEmpty(t) ? null : t.Length > max ? t[..max] : t;
    }

    private async Task<string?> ApplyAsync(Guid tenantId, Prescription p, SavePrescriptionDto dto)
    {
        if (!DateOnly.TryParse(dto.IssuedOn, out var issued)) return "Bitte das Ausstellungsdatum angeben.";
        DateOnly? startBy = null;
        if (!string.IsNullOrWhiteSpace(dto.StartBy))
        {
            if (!DateOnly.TryParse(dto.StartBy, out var sb)) return "Ungültiges Datum für den Behandlungsbeginn.";
            startBy = sb;
        }
        var remedy = Clean(dto.Remedy, 100);
        if (remedy == null) return "Bitte das Heilmittel angeben (z. B. KG).";
        if (dto.Units is < 1 or > 100) return "Die Anzahl der Einheiten muss zwischen 1 und 100 liegen.";
        if (!PayerTypes.Contains(dto.PayerType)) return "Unbekannter Kostenträger.";
        if (dto.ServiceId is { } sid && !await _db.Services.AnyAsync(s => s.Id == sid && s.TenantId == tenantId))
            return "Leistung nicht gefunden.";

        p.IssuedOn = issued;
        p.StartBy = startBy ?? issued.AddDays(StartByDefaultDays);
        p.Physician = Clean(dto.Physician, 200);
        p.Remedy = remedy;
        p.ServiceId = dto.ServiceId;
        p.Units = dto.Units;
        p.Frequency = Clean(dto.Frequency, 50);
        p.PayerType = dto.PayerType;
        p.Notes = Clean(dto.Notes, 1000);
        p.UpdatedAt = DateTime.UtcNow;
        return null;
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SavePrescriptionDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        if (!await _db.Customers.AnyAsync(c => c.Id == dto.CustomerId && c.TenantId == tenantId && c.MergedIntoCustomerId == null))
            return NotFound(new { message = "Patient nicht gefunden" });
        var p = new Prescription { TenantId = tenantId, CustomerId = dto.CustomerId };
        if (await ApplyAsync(tenantId, p, dto) is { } error) return BadRequest(new { message = error });
        _db.Prescriptions.Add(p);
        await _db.SaveChangesAsync();
        return Ok(await ToDtoAsync(p, CustomerMarketingRules.StudioNow().today));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] SavePrescriptionDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var p = await _db.Prescriptions.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (p == null) return NotFound(new { message = "Verordnung nicht gefunden" });
        if (await ApplyAsync(tenantId, p, dto) is { } error) return BadRequest(new { message = error });
        await _db.SaveChangesAsync();
        return Ok(await ToDtoAsync(p, CustomerMarketingRules.StudioNow().today));
    }

    public record ClosePrescriptionDto(bool Closed);

    [HttpPost("{id:guid}/close")]
    public async Task<IActionResult> Close(Guid id, [FromBody] ClosePrescriptionDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var p = await _db.Prescriptions.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (p == null) return NotFound(new { message = "Verordnung nicht gefunden" });
        p.ClosedAt = dto.Closed ? DateTime.UtcNow : null;
        p.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(await ToDtoAsync(p, CustomerMarketingRules.StudioNow().today));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var p = await _db.Prescriptions.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (p == null) return NotFound(new { message = "Verordnung nicht gefunden" });
        if (await _db.Bookings.AnyAsync(b => b.PrescriptionId == id))
            return Conflict(new { message = "Es hängen schon Termine an dieser Verordnung. Bitte stattdessen abschließen." });
        _db.Prescriptions.Remove(p);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ── Serientermine ─────────────────────────────────────────────

    public record SeriesDto(string FirstDate, string StartTime, int IntervalDays, int Count, Guid EmployeeId);

    private async Task<(Prescription? p, Service? service, List<(DateOnly Date, TimeOnly Start, TimeOnly End, bool Available, string? Reason)> plan, IActionResult? error)>
        PlanAsync(Guid tenantId, Guid id, SeriesDto dto)
    {
        var p = await _db.Prescriptions.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (p == null) return (null, null, new(), NotFound(new { message = "Verordnung nicht gefunden" }));
        if (p.ServiceId is not { } serviceId) return (p, null, new(), BadRequest(new { message = "Bitte der Verordnung zuerst eine Leistung zuordnen (für die Termindauer)." }));
        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == serviceId && s.TenantId == tenantId && s.IsActive);
        if (service == null) return (p, null, new(), BadRequest(new { message = "Die zugeordnete Leistung ist nicht mehr aktiv." }));
        if (!DateOnly.TryParse(dto.FirstDate, out var first) || !TimeOnly.TryParse(dto.StartTime, out var start))
            return (p, service, new(), BadRequest(new { message = "Bitte Datum und Uhrzeit des ersten Termins angeben." }));
        if (dto.IntervalDays is < 1 or > 60) return (p, service, new(), BadRequest(new { message = "Der Abstand muss zwischen 1 und 60 Tagen liegen." }));
        if (dto.Count is < 1 or > MaxSeriesCount) return (p, service, new(), BadRequest(new { message = $"Bitte 1 bis {MaxSeriesCount} Termine planen." }));
        if (!await _db.Employees.AnyAsync(e => e.Id == dto.EmployeeId && e.TenantId == tenantId && e.IsActive))
            return (p, service, new(), BadRequest(new { message = "Bitte eine Therapeutin / einen Therapeuten wählen." }));

        var (today, now) = CustomerMarketingRules.StudioNow();
        var end = start.AddMinutes(service.DurationMinutes);
        var plan = new List<(DateOnly, TimeOnly, TimeOnly, bool, string?)>();
        for (var i = 0; i < dto.Count; i++)
        {
            var date = first.AddDays(i * dto.IntervalDays);
            if (date < today || (date == today && start <= now)) { plan.Add((date, start, end, false, "liegt in der Vergangenheit")); continue; }
            var free = await _availability.IsTimeSlotAvailableForEmployeeAsync(date, start, end, dto.EmployeeId, tenantId);
            if (free)
            {
                var (roomNeeded, room) = await ResourceRules.FindFreeResourceAsync(_db, tenantId, service, date, start, end);
                if (roomNeeded && room == null) { plan.Add((date, start, end, false, "kein Raum frei")); continue; }
            }
            plan.Add((date, start, end, free, free ? null : "belegt oder außerhalb der Arbeitszeit"));
        }
        return (p, service, plan, null);
    }

    [HttpPost("{id:guid}/series/preview")]
    public async Task<IActionResult> PreviewSeries(Guid id, [FromBody] SeriesDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var (_, _, plan, error) = await PlanAsync(tenantId, id, dto);
        if (error != null) return error;
        return Ok(plan.Select(x => new { date = x.Date.ToString("yyyy-MM-dd"), startTime = x.Start.ToString("HH:mm"), endTime = x.End.ToString("HH:mm"), available = x.Available, reason = x.Reason }));
    }

    /// <summary>Books every free date of the plan (busy ones are skipped and reported). No confirmation emails per date.</summary>
    [HttpPost("{id:guid}/series")]
    public async Task<IActionResult> CreateSeries(Guid id, [FromBody] SeriesDto dto)
    {
        var (tenantId, deny) = await RequireAdminAsync();
        if (deny != null) return deny;
        var (p, service, plan, error) = await PlanAsync(tenantId, id, dto);
        if (error != null) return error;

        var free = plan.Where(x => x.Available).ToList();
        if (free.Count == 0) return BadRequest(new { message = "Keiner der geplanten Termine ist frei." });

        // Same monthly booking limit as every other booking path.
        var subscription = await _db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        var limits = PlanLimits.Get(subscription?.Plan ?? SubscriptionPlan.Trial);
        if (!PlanLimits.IsUnlimited(limits.MaxBookingsPerMonth))
        {
            var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var monthCount = await _db.Bookings.CountAsync(b => b.TenantId == tenantId && b.CreatedAt >= monthStart && b.Status != BookingStatus.Cancelled);
            if (monthCount + free.Count > limits.MaxBookingsPerMonth)
                return Conflict(new { message = $"Das monatliche Buchungskontingent ({limits.MaxBookingsPerMonth}) reicht für diese Serie nicht aus." });
        }

        var customer = await _db.Customers.FirstAsync(c => c.Id == p!.CustomerId);
        var created = new List<object>();
        foreach (var x in free)
        {
            var (_, room) = await ResourceRules.FindFreeResourceAsync(_db, tenantId, service!, x.Date, x.Start, x.End);
            var booking = new Booking
            {
                TenantId = tenantId, CustomerId = customer.Id, ServiceId = service!.Id, EmployeeId = dto.EmployeeId,
                LocationId = service.LocationId, BookingDate = x.Date, StartTime = x.Start, EndTime = x.End,
                Status = BookingStatus.Confirmed, PrescriptionId = p!.Id, ResourceId = room,
                ContactFirstName = customer.FirstName, ContactLastName = customer.LastName,
                AdminNotes = $"Serie: {p.Remedy}",
            };
            _db.Bookings.Add(booking);
            created.Add(new { booking.Id, date = x.Date.ToString("yyyy-MM-dd"), startTime = x.Start.ToString("HH:mm") });
        }
        customer.TotalBookings += free.Count;
        customer.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return Ok(new
        {
            created,
            skipped = plan.Where(x => !x.Available).Select(x => new { date = x.Date.ToString("yyyy-MM-dd"), reason = x.Reason }),
            prescription = await ToDtoAsync(p!, CustomerMarketingRules.StudioNow().today),
        });
    }
}
