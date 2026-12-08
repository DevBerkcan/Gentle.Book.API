// Controllers/NisvController.cs
// NiSV-Modul for Beauty studios (see Configuration/NisvGate.cs, Data/Entities/Nisv.cs).
//
// Authorization, applied to every endpoint:
//  - Tenant isolation: all NiSV entities, Customer, Employee and Service carry the global tenant
//    query filter, so ids from another studio resolve to "not found".
//  - Roles: TenantAdmin / SuperAdmin impersonation / LocationAdmin. Switching the module on/off
//    is TenantAdmin (or SuperAdmin) only. Employees have no access in this version.
//  - Writes require the module to be ON (NisvRules.GetStatusAsync: switched on + Beauty + plan).
//    Reads stay available whenever data exists, even after a downgrade or switching the module
//    off — the protocols are legally required for 10 years and must stay reachable.
//  - Protocols are immutable: no update/delete endpoint, only "void" with a reason.
using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

[ApiController]
[Route("api/nisv")]
[Authorize]
public class NisvController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly AuditService _audit;

    public NisvController(GentleBookDbContext db, ITenantContext tenantContext, AuditService audit)
    {
        _db = db;
        _tenantContext = tenantContext;
        _audit = audit;
    }

    // ── Access helpers ───────────────────────────────────────────

    private string? Role => JwtService.GetRole(User);
    private bool IsOwner => Role is "TenantAdmin" or "SuperAdmin";
    private bool IsAnyAdmin => IsOwner || Role == "LocationAdmin";
    private Guid? CurrentUserId => JwtService.GetUserId(User);

    private (Guid tenantId, IActionResult? deny) RequireAdmin(bool ownerOnly = false)
    {
        if (_tenantContext.TenantId is not { } tenantId)
            return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        if (ownerOnly ? !IsOwner : !IsAnyAdmin) return (tenantId, Forbid());
        return (tenantId, null);
    }

    /// <summary>Admin + module switched on and still allowed (Beauty + Pro/Agency/Trial).</summary>
    private async Task<(Guid tenantId, IActionResult? deny)> RequireWritableAsync()
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return (tenantId, deny);

        var status = await NisvRules.GetStatusAsync(_db, tenantId);
        if (status.Enabled) return (tenantId, null);
        if (!status.Available)
        {
            return (tenantId, StatusCode(402, new
            {
                message = status.UnavailableReason,
                feature = NisvGate.FeatureKey,
                upgrade = NisvGate.IsIndustryAllowed(status.Industry),
                currentPlan = PlanLimits.Get(status.Plan).DisplayName,
                requiredPlan = PlanLimits.Get(SubscriptionPlan.Professional).DisplayName,
            }));
        }
        return (tenantId, Conflict(new { message = "Das NiSV-Modul ist ausgeschaltet. Bitte zuerst in den NiSV-Einstellungen aktivieren." }));
    }

    private static string? Clean(string? value, int max)
    {
        var t = value?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length > max ? t[..max] : t;
    }

    private static object TechnologyInfo(NisvTechnology t) => new
    {
        key = t.ToString(),
        label = NisvGate.Label(t),
        paragraph = NisvGate.Paragraph(t),
        physicianOnly = NisvGate.PhysicianOnly(t),
    };

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private static string QualificationStatus(NisvQualification q)
    {
        var today = Today;
        if (q.ValidUntil < today) return "Expired";
        if (q.ValidUntil <= today.AddDays(NisvGate.ExpiryWarningDays)) return "ExpiringSoon";
        return "Valid";
    }

    // ── Settings ─────────────────────────────────────────────────

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return deny;

        var status = await NisvRules.GetStatusAsync(_db, tenantId);
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);
        var hasData = await _db.NisvConsultations.AnyAsync() || await _db.NisvTreatmentRecords.AnyAsync()
                      || await _db.NisvQualifications.AnyAsync() || await _db.NisvDevices.AnyAsync();

        return Ok(new
        {
            available = status.Available,
            unavailableReason = status.UnavailableReason,
            switchedOn = settings?.NisvEnabled == true,
            enabled = status.Enabled,
            enabledAt = settings?.NisvEnabledAt,
            hasData,
            canToggle = IsOwner,
            retentionYears = NisvGate.RetentionYears,
            technologies = Enum.GetValues<NisvTechnology>().Select(TechnologyInfo),
        });
    }

    [HttpPut("settings")]
    public async Task<IActionResult> UpdateSettings([FromBody] UpdateNisvSettingsDto dto)
    {
        var (tenantId, deny) = RequireAdmin(ownerOnly: true);
        if (deny != null) return deny;

        var status = await NisvRules.GetStatusAsync(_db, tenantId);
        if (dto.Enabled && !status.Available)
            return BadRequest(new { message = status.UnavailableReason });

        var settings = await _db.TenantSettings.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (settings == null) return NotFound();

        settings.NisvEnabled = dto.Enabled;
        if (dto.Enabled && settings.NisvEnabledAt == null) settings.NisvEnabledAt = DateTime.UtcNow;
        settings.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.LogAsync(dto.Enabled ? "nisv.enabled" : "nisv.disabled", "TenantSettings", settings.Id.ToString(),
            dto.Enabled ? "NiSV-Modul aktiviert" : "NiSV-Modul deaktiviert (Protokolle bleiben erhalten)", tenantId);

        return await GetSettings();
    }

    // ── Overview / warnings ──────────────────────────────────────

    [HttpGet("overview")]
    public async Task<IActionResult> GetOverview()
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return deny;

        var today = Today;
        var horizon = today.AddDays(30);

        var qualifications = await _db.NisvQualifications.AsNoTracking().Include(q => q.Employee).ToListAsync();
        var qualificationWarnings = qualifications
            .Where(q => QualificationStatus(q) != "Valid" && q.Employee.IsActive)
            .OrderBy(q => q.ValidUntil)
            .Select(q => new
            {
                q.Id, q.EmployeeId, employeeName = q.Employee.Name, technology = q.Technology.ToString(),
                validUntil = q.ValidUntil.ToString("yyyy-MM-dd"), status = QualificationStatus(q),
            })
            .ToList();

        var nisvServices = await _db.Services.AsNoTracking()
            .Where(s => s.NisvTechnology != null)
            .Select(s => new { s.Id, s.Name, s.NisvTechnology })
            .ToListAsync();
        var serviceIds = nisvServices.Select(s => s.Id).ToList();
        var serviceTech = nisvServices.ToDictionary(s => s.Id, s => s.NisvTechnology!.Value);

        var bookings = serviceIds.Count == 0 ? new() : await _db.Bookings.AsNoTracking()
            .Where(b => serviceIds.Contains(b.ServiceId)
                        && b.BookingDate >= today && b.BookingDate <= horizon
                        && (b.Status == BookingStatus.Pending || b.Status == BookingStatus.Confirmed))
            .OrderBy(b => b.BookingDate).ThenBy(b => b.StartTime)
            .Select(b => new
            {
                b.Id, b.BookingDate, b.StartTime, b.CustomerId, b.ServiceId, b.EmployeeId,
                CustomerName = b.Customer.FirstName + " " + b.Customer.LastName,
                ServiceName = b.Service.Name,
                EmployeeName = b.Employee != null ? b.Employee.Name : null,
            })
            .ToListAsync();

        var customerIds = bookings.Select(b => b.CustomerId).Distinct().ToList();
        var consulted = (await _db.NisvConsultations.AsNoTracking()
                .Where(c => customerIds.Contains(c.CustomerId) && c.VoidedAt == null)
                .Select(c => new { c.CustomerId, c.Technology })
                .ToListAsync())
            .Select(c => (c.CustomerId, c.Technology))
            .ToHashSet();

        var bookingIssues = bookings.Select(b =>
        {
            var tech = serviceTech[b.ServiceId];
            var issues = new List<string>();
            if (b.EmployeeId == null) issues.Add("NoOperator");
            else if (!qualifications.Any(q => q.EmployeeId == b.EmployeeId && q.Technology == tech
                                              && q.CertifiedOn <= b.BookingDate && q.ValidUntil >= b.BookingDate))
                issues.Add("OperatorNotQualified");
            if (!consulted.Contains((b.CustomerId, tech))) issues.Add("NoConsultation");
            return new
            {
                bookingId = b.Id, bookingNumber = Booking.GenerateBookingNumber(b.BookingDate, b.Id), date = b.BookingDate.ToString("yyyy-MM-dd"), time = b.StartTime.ToString("HH:mm"),
                b.CustomerId, b.CustomerName, b.ServiceName, b.EmployeeName, technology = tech.ToString(), issues,
            };
        }).Where(x => x.issues.Count > 0).ToList();

        var devices = await _db.NisvDevices.AsNoTracking().Where(d => d.DecommissionedOn == null).ToListAsync();
        var deviceIds = devices.Select(d => d.Id).ToList();
        var lastMaintenance = (await _db.NisvDeviceLogEntries.AsNoTracking()
                .Where(l => deviceIds.Contains(l.DeviceId) && l.Type == NisvDeviceLogType.Maintenance)
                .GroupBy(l => l.DeviceId)
                .Select(g => new { DeviceId = g.Key, Last = g.Max(l => l.OccurredOn) })
                .ToListAsync())
            .ToDictionary(x => x.DeviceId, x => x.Last);
        var deviceWarnings = devices
            .Select(d =>
            {
                var issues = new List<string>();
                if (d.ReportedToAuthorityOn == null) issues.Add("NotReported");
                if (!lastMaintenance.TryGetValue(d.Id, out var last) || last < today.AddYears(-1)) issues.Add("MaintenanceDue");
                return new { d.Id, d.Name, technology = d.Technology.ToString(), issues };
            })
            .Where(x => x.issues.Count > 0)
            .ToList();

        var physicianOnlyHints = nisvServices
            .Where(s => NisvGate.LooksPhysicianOnly(s.Name))
            .Select(s => new { s.Id, s.Name, technology = s.NisvTechnology!.Value.ToString() })
            .ToList();

        return Ok(new
        {
            counts = new
            {
                nisvServices = nisvServices.Count,
                qualifiedEmployees = qualifications.Where(q => QualificationStatus(q) != "Expired").Select(q => q.EmployeeId).Distinct().Count(),
                devices = devices.Count,
                consultations = await _db.NisvConsultations.CountAsync(c => c.VoidedAt == null),
                treatmentRecords = await _db.NisvTreatmentRecords.CountAsync(r => r.VoidedAt == null),
            },
            qualificationWarnings,
            bookingIssues,
            deviceWarnings,
            physicianOnlyHints,
        });
    }

    // ── Services: which treatment uses which technology ──────────

    [HttpGet("services")]
    public async Task<IActionResult> GetServices()
    {
        var (_, deny) = RequireAdmin();
        if (deny != null) return deny;

        var services = await _db.Services.AsNoTracking()
            .OrderBy(s => s.Category.DisplayOrder).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, CategoryName = s.Category.Name, s.IsActive, s.NisvTechnology })
            .ToListAsync();

        return Ok(services.Select(s => new
        {
            s.Id, s.Name, s.CategoryName, s.IsActive,
            technology = s.NisvTechnology?.ToString(),
            physicianOnlyHint = s.NisvTechnology != null && NisvGate.LooksPhysicianOnly(s.Name),
        }));
    }

    [HttpPut("services/{id:guid}")]
    public async Task<IActionResult> SetServiceTechnology(Guid id, [FromBody] SetServiceTechnologyDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == id);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden." });

        NisvTechnology? technology = null;
        if (!string.IsNullOrWhiteSpace(dto.Technology))
        {
            if (!Enum.TryParse<NisvTechnology>(dto.Technology, out var parsed))
                return BadRequest(new { message = "Unbekannte NiSV-Technologie." });
            technology = parsed;
        }

        var previous = service.NisvTechnology;
        service.NisvTechnology = technology;
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.service_technology_set", "Service", service.Id.ToString(),
            $"{service.Name}: {(previous?.ToString() ?? "—")} → {(technology?.ToString() ?? "—")}", tenantId);

        return Ok(new
        {
            service.Id, service.Name, technology = technology?.ToString(),
            physicianOnlyHint = technology != null && NisvGate.LooksPhysicianOnly(service.Name),
        });
    }

    // ── Employees + Fachkunde ────────────────────────────────────

    [HttpGet("employees")]
    public async Task<IActionResult> GetEmployees()
    {
        var (_, deny) = RequireAdmin();
        if (deny != null) return deny;

        var employees = await _db.Employees.AsNoTracking()
            .OrderBy(e => e.Name)
            .Select(e => new { e.Id, e.Name, e.IsActive })
            .ToListAsync();
        var qualifications = await _db.NisvQualifications.AsNoTracking().ToListAsync();

        return Ok(employees.Select(e => new
        {
            e.Id, e.Name, e.IsActive,
            qualifications = qualifications
                .Where(q => q.EmployeeId == e.Id)
                .OrderBy(q => q.Technology)
                .Select(ToQualificationDto),
        }));
    }

    private static object ToQualificationDto(NisvQualification q) => new
    {
        q.Id, q.EmployeeId, technology = q.Technology.ToString(),
        certifiedOn = q.CertifiedOn.ToString("yyyy-MM-dd"),
        validUntil = q.ValidUntil.ToString("yyyy-MM-dd"),
        q.CertificationBody, q.CertificateNumber, q.Notes,
        status = QualificationStatus(q),
    };

    [HttpPost("qualifications")]
    public async Task<IActionResult> CreateQualification([FromBody] SaveQualificationDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == dto.EmployeeId);
        if (employee == null) return NotFound(new { message = "Mitarbeiter:in nicht gefunden." });

        var (q, error) = BuildQualification(dto, new NisvQualification { TenantId = tenantId, EmployeeId = employee.Id });
        if (error != null) return BadRequest(new { message = error });

        _db.NisvQualifications.Add(q!);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.qualification_created", "NisvQualification", q!.Id.ToString(),
            $"{employee.Name}: {NisvGate.Label(q.Technology)} gültig bis {q.ValidUntil:dd.MM.yyyy}", tenantId);
        return Ok(ToQualificationDto(q));
    }

    [HttpPut("qualifications/{id:guid}")]
    public async Task<IActionResult> UpdateQualification(Guid id, [FromBody] SaveQualificationDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var existing = await _db.NisvQualifications.Include(x => x.Employee).FirstOrDefaultAsync(x => x.Id == id);
        if (existing == null) return NotFound(new { message = "Nachweis nicht gefunden." });

        var (q, error) = BuildQualification(dto, existing);
        if (error != null) return BadRequest(new { message = error });
        q!.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.qualification_updated", "NisvQualification", q.Id.ToString(),
            $"{existing.Employee.Name}: {NisvGate.Label(q.Technology)} gültig bis {q.ValidUntil:dd.MM.yyyy}", tenantId);
        return Ok(ToQualificationDto(q));
    }

    private static (NisvQualification? q, string? error) BuildQualification(SaveQualificationDto dto, NisvQualification target)
    {
        if (!Enum.TryParse<NisvTechnology>(dto.Technology, out var technology))
            return (null, "Bitte eine Fachkundegruppe auswählen.");
        if (!DateOnly.TryParse(dto.CertifiedOn, out var certifiedOn))
            return (null, "Bitte das Datum der Prüfung bzw. der letzten Aktualisierung angeben.");
        if (certifiedOn > Today)
            return (null, "Das Prüfungsdatum darf nicht in der Zukunft liegen.");

        var validUntil = NisvGate.DefaultValidUntil(certifiedOn);
        if (!string.IsNullOrWhiteSpace(dto.ValidUntil))
        {
            if (!DateOnly.TryParse(dto.ValidUntil, out validUntil))
                return (null, "Ungültiges Ablaufdatum.");
            if (validUntil < certifiedOn)
                return (null, "Das Ablaufdatum muss nach dem Prüfungsdatum liegen.");
        }

        target.Technology = technology;
        target.CertifiedOn = certifiedOn;
        target.ValidUntil = validUntil;
        target.CertificationBody = Clean(dto.CertificationBody, 200);
        target.CertificateNumber = Clean(dto.CertificateNumber, 100);
        target.Notes = Clean(dto.Notes, 1000);
        return (target, null);
    }

    [HttpDelete("qualifications/{id:guid}")]
    public async Task<IActionResult> DeleteQualification(Guid id)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var q = await _db.NisvQualifications.Include(x => x.Employee).FirstOrDefaultAsync(x => x.Id == id);
        if (q == null) return NotFound(new { message = "Nachweis nicht gefunden." });
        _db.NisvQualifications.Remove(q);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.qualification_deleted", "NisvQualification", id.ToString(),
            $"{q.Employee.Name}: {NisvGate.Label(q.Technology)}", tenantId);
        return NoContent();
    }

    // ── Gerätebuch ───────────────────────────────────────────────

    private static object ToDeviceDto(NisvDevice d, IEnumerable<NisvDeviceLogEntry>? log = null) => new
    {
        d.Id, technology = d.Technology.ToString(), d.Name, d.Manufacturer, d.Model, d.SerialNumber, d.Location,
        installedOn = d.InstalledOn?.ToString("yyyy-MM-dd"),
        reportedToAuthorityOn = d.ReportedToAuthorityOn?.ToString("yyyy-MM-dd"),
        d.AuthorityName,
        decommissionedOn = d.DecommissionedOn?.ToString("yyyy-MM-dd"),
        log = log?.OrderByDescending(l => l.OccurredOn).ThenByDescending(l => l.CreatedAt).Select(l => new
        {
            l.Id, type = l.Type.ToString(), occurredOn = l.OccurredOn.ToString("yyyy-MM-dd"),
            l.Description, l.PerformedBy, l.EmployeeId, l.EmployeeName, l.CreatedAt,
        }),
    };

    [HttpGet("devices")]
    public async Task<IActionResult> GetDevices()
    {
        var (_, deny) = RequireAdmin();
        if (deny != null) return deny;

        var devices = await _db.NisvDevices.AsNoTracking().Include(d => d.LogEntries)
            .OrderBy(d => d.DecommissionedOn != null).ThenBy(d => d.Name)
            .ToListAsync();
        return Ok(devices.Select(d => ToDeviceDto(d, d.LogEntries)));
    }

    [HttpPost("devices")]
    public async Task<IActionResult> CreateDevice([FromBody] SaveDeviceDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var device = new NisvDevice { TenantId = tenantId };
        var error = ApplyDevice(dto, device);
        if (error != null) return BadRequest(new { message = error });

        _db.NisvDevices.Add(device);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.device_created", "NisvDevice", device.Id.ToString(), device.Name, tenantId);
        return Ok(ToDeviceDto(device, Array.Empty<NisvDeviceLogEntry>()));
    }

    [HttpPut("devices/{id:guid}")]
    public async Task<IActionResult> UpdateDevice(Guid id, [FromBody] SaveDeviceDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var device = await _db.NisvDevices.Include(d => d.LogEntries).FirstOrDefaultAsync(d => d.Id == id);
        if (device == null) return NotFound(new { message = "Gerät nicht gefunden." });
        var error = ApplyDevice(dto, device);
        if (error != null) return BadRequest(new { message = error });
        device.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.device_updated", "NisvDevice", device.Id.ToString(), device.Name, tenantId);
        return Ok(ToDeviceDto(device, device.LogEntries));
    }

    private static string? ApplyDevice(SaveDeviceDto dto, NisvDevice device)
    {
        if (!Enum.TryParse<NisvTechnology>(dto.Technology, out var technology))
            return "Bitte die Gerätetechnik auswählen.";
        var name = Clean(dto.Name, 200);
        if (name == null) return "Bitte eine Bezeichnung für das Gerät angeben.";

        if (!TryParseOptionalDate(dto.InstalledOn, out var installedOn)) return "Ungültiges Installationsdatum.";
        if (!TryParseOptionalDate(dto.ReportedToAuthorityOn, out var reportedOn)) return "Ungültiges Datum der Anzeige.";
        if (!TryParseOptionalDate(dto.DecommissionedOn, out var decommissionedOn)) return "Ungültiges Datum der Außerbetriebnahme.";

        device.Technology = technology;
        device.Name = name;
        device.Manufacturer = Clean(dto.Manufacturer, 200);
        device.Model = Clean(dto.Model, 200);
        device.SerialNumber = Clean(dto.SerialNumber, 100);
        device.Location = Clean(dto.Location, 200);
        device.InstalledOn = installedOn;
        device.ReportedToAuthorityOn = reportedOn;
        device.AuthorityName = Clean(dto.AuthorityName, 200);
        device.DecommissionedOn = decommissionedOn;
        return null;
    }

    private static bool TryParseOptionalDate(string? input, out DateOnly? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(input)) return true;
        if (!DateOnly.TryParse(input, out var parsed)) return false;
        value = parsed;
        return true;
    }

    /// <summary>Only a device without any Gerätebuch entry or treatment record may be deleted (e.g. a typo). Otherwise: decommission.</summary>
    [HttpDelete("devices/{id:guid}")]
    public async Task<IActionResult> DeleteDevice(Guid id)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var device = await _db.NisvDevices.Include(d => d.LogEntries).FirstOrDefaultAsync(d => d.Id == id);
        if (device == null) return NotFound(new { message = "Gerät nicht gefunden." });
        if (device.LogEntries.Count > 0 || await _db.NisvTreatmentRecords.AnyAsync(r => r.DeviceId == id))
            return Conflict(new { message = "Für dieses Gerät gibt es bereits Einträge. Es muss 3 Jahre nach der letzten Nutzung aufbewahrt werden – bitte stattdessen ein Datum der Außerbetriebnahme eintragen." });

        _db.NisvDevices.Remove(device);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.device_deleted", "NisvDevice", id.ToString(), device.Name, tenantId);
        return NoContent();
    }

    [HttpPost("devices/{id:guid}/log")]
    public async Task<IActionResult> AddDeviceLogEntry(Guid id, [FromBody] CreateDeviceLogEntryDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var device = await _db.NisvDevices.FirstOrDefaultAsync(d => d.Id == id);
        if (device == null) return NotFound(new { message = "Gerät nicht gefunden." });
        if (!Enum.TryParse<NisvDeviceLogType>(dto.Type, out var type))
            return BadRequest(new { message = "Bitte die Art des Eintrags auswählen." });
        if (!DateOnly.TryParse(dto.OccurredOn, out var occurredOn) || occurredOn > Today)
            return BadRequest(new { message = "Bitte ein gültiges Datum (nicht in der Zukunft) angeben." });
        var description = Clean(dto.Description, 2000);
        if (description == null) return BadRequest(new { message = "Bitte beschreiben Sie den Eintrag." });

        string? employeeName = null;
        if (dto.EmployeeId is { } empId)
        {
            employeeName = await _db.Employees.Where(e => e.Id == empId).Select(e => e.Name).FirstOrDefaultAsync();
            if (employeeName == null) return BadRequest(new { message = "Mitarbeiter:in nicht gefunden." });
        }
        if (type == NisvDeviceLogType.Briefing && employeeName == null)
            return BadRequest(new { message = "Bei einer Einweisung bitte die eingewiesene Person auswählen." });

        var entry = new NisvDeviceLogEntry
        {
            TenantId = tenantId, DeviceId = device.Id, Type = type, OccurredOn = occurredOn,
            Description = description, PerformedBy = Clean(dto.PerformedBy, 200),
            EmployeeId = dto.EmployeeId, EmployeeName = employeeName, CreatedByUserId = CurrentUserId,
        };
        _db.NisvDeviceLogEntries.Add(entry);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.device_log_added", "NisvDevice", device.Id.ToString(), $"{device.Name}: {type} am {occurredOn:dd.MM.yyyy}", tenantId);
        return Ok(new
        {
            entry.Id, type = entry.Type.ToString(), occurredOn = entry.OccurredOn.ToString("yyyy-MM-dd"),
            entry.Description, entry.PerformedBy, entry.EmployeeId, entry.EmployeeName, entry.CreatedAt,
        });
    }

    // ── Customer protocols ───────────────────────────────────────

    [HttpGet("customers/{customerId:guid}")]
    public async Task<IActionResult> GetCustomerProtocols(Guid customerId)
    {
        var (_, deny) = RequireAdmin();
        if (deny != null) return deny;

        var customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId);
        if (customer == null) return NotFound(new { message = "Kunde nicht gefunden." });

        var consultations = await _db.NisvConsultations.AsNoTracking()
            .Where(c => c.CustomerId == customerId)
            .OrderByDescending(c => c.ConsultedAt)
            .ToListAsync();
        var treatments = await _db.NisvTreatmentRecords.AsNoTracking()
            .Where(r => r.CustomerId == customerId)
            .OrderByDescending(r => r.TreatedAt)
            .ToListAsync();

        return Ok(new
        {
            customerId, customerName = customer.FullName,
            consultations = consultations.Select(c => ToConsultationDto(c, includeSignature: false)),
            treatments = treatments.Select(ToTreatmentDto),
        });
    }

    [HttpGet("protocols")]
    public async Task<IActionResult> SearchProtocols([FromQuery] string? search, [FromQuery] int take = 100)
    {
        var (_, deny) = RequireAdmin();
        if (deny != null) return deny;
        take = Math.Clamp(take, 1, 500);
        var term = search?.Trim();

        var consultations = _db.NisvConsultations.AsNoTracking();
        var treatments = _db.NisvTreatmentRecords.AsNoTracking();
        if (!string.IsNullOrEmpty(term))
        {
            consultations = consultations.Where(c => c.CustomerName.Contains(term));
            treatments = treatments.Where(r => r.CustomerName.Contains(term));
        }

        var c = await consultations.OrderByDescending(x => x.ConsultedAt).Take(take).ToListAsync();
        var t = await treatments.OrderByDescending(x => x.TreatedAt).Take(take).ToListAsync();
        var items = c.Select(x => new { kind = "Consultation", x.Id, x.CustomerId, x.CustomerName, technology = x.Technology.ToString(), at = x.ConsultedAt, by = x.ConsultantName, voided = x.VoidedAt != null })
            .Concat(t.Select(x => new { kind = "Treatment", x.Id, x.CustomerId, x.CustomerName, technology = x.Technology.ToString(), at = x.TreatedAt, by = x.OperatorName, voided = x.VoidedAt != null }))
            .OrderByDescending(x => x.at)
            .Take(take);
        return Ok(items);
    }

    private static object ToConsultationDto(NisvConsultation c, bool includeSignature) => new
    {
        c.Id, c.CustomerId, technology = c.Technology.ToString(), c.CustomerName,
        customerBirthDate = c.CustomerBirthDate?.ToString("yyyy-MM-dd"),
        c.ServiceId, c.ServiceName, c.EmployeeId, c.ConsultantName, c.ConsultedAt,
        c.ExplainedProcedure, c.ExplainedRisks, c.ExplainedAlternatives, c.TreatmentPlan,
        c.MedicalClarificationAdvised, c.MedicalClarificationNote, c.ContraindicationNotes, c.Notes,
        c.ConsentGiven, c.ConsentSignerName,
        hasSignature = c.SignatureDataUrl != null,
        signatureDataUrl = includeSignature ? c.SignatureDataUrl : null,
        deleteAfter = c.DeleteAfter.ToString("yyyy-MM-dd"),
        c.VoidedAt, c.VoidReason, c.CreatedAt,
    };

    private static object ToTreatmentDto(NisvTreatmentRecord r) => new
    {
        r.Id, r.CustomerId, technology = r.Technology.ToString(), r.ConsultationId, r.CustomerName,
        r.BookingId, r.ServiceId, r.ServiceName, r.EmployeeId, r.OperatorName, r.DeviceId, r.DeviceName,
        r.TreatedAt, r.BodyArea, r.SkinType, r.Parameters, r.DeviceCheckDone, r.ContraindicationsChecked,
        r.TestPatch, r.SkinReaction, r.Notes,
        deleteAfter = r.DeleteAfter.ToString("yyyy-MM-dd"),
        r.VoidedAt, r.VoidReason, r.CreatedAt,
    };

    [HttpGet("consultations/{id:guid}")]
    public async Task<IActionResult> GetConsultation(Guid id)
    {
        var (_, deny) = RequireAdmin();
        if (deny != null) return deny;
        var c = await _db.NisvConsultations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        return c == null ? NotFound(new { message = "Protokoll nicht gefunden." }) : Ok(ToConsultationDto(c, includeSignature: true));
    }

    [HttpPost("consultations")]
    public async Task<IActionResult> CreateConsultation([FromBody] CreateConsultationDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == dto.CustomerId);
        if (customer == null) return NotFound(new { message = "Kunde nicht gefunden." });
        if (customer.MergedIntoCustomerId != null)
            return BadRequest(new { message = "Diese Kundenkarte wurde zusammengeführt. Bitte die zusammengeführte Karte verwenden." });
        if (!Enum.TryParse<NisvTechnology>(dto.Technology, out var technology))
            return BadRequest(new { message = "Bitte die Behandlungstechnik auswählen." });

        if (!dto.ExplainedProcedure || !dto.ExplainedRisks || !dto.ExplainedAlternatives)
            return BadRequest(new { message = "Bitte bestätigen Sie, dass über Anwendung und Wirkung, Risiken und Nebenwirkungen sowie Alternativen aufgeklärt wurde (§ 3 Abs. 1 Nr. 6 NiSV)." });
        var plan = Clean(dto.TreatmentPlan, 4000);
        if (plan == null) return BadRequest(new { message = "Bitte den individuellen Behandlungsplan eintragen." });
        if (!dto.ConsentGiven) return BadRequest(new { message = "Ohne Einverständniserklärung der Kundin/des Kunden darf nicht behandelt werden." });
        var signer = Clean(dto.ConsentSignerName, 250);
        if (signer == null) return BadRequest(new { message = "Bitte den Namen der unterschreibenden Person eintragen." });

        var signature = dto.SignatureDataUrl?.Trim();
        if (string.IsNullOrEmpty(signature)) signature = null;
        if (signature != null && (!signature.StartsWith("data:image/png;base64,", StringComparison.Ordinal) || signature.Length > NisvGate.MaxSignatureLength))
            return BadRequest(new { message = "Die Unterschrift konnte nicht gespeichert werden. Bitte erneut unterschreiben." });

        DateOnly? birthDate = null;
        if (!string.IsNullOrWhiteSpace(dto.CustomerBirthDate))
        {
            if (!DateOnly.TryParse(dto.CustomerBirthDate, out var bd) || bd > Today) return BadRequest(new { message = "Ungültiges Geburtsdatum." });
            birthDate = bd;
        }

        var (consultantName, consultantError) = await ResolvePersonAsync(dto.EmployeeId, dto.ConsultantName);
        if (consultantError != null) return BadRequest(new { message = consultantError });

        string? serviceName = null;
        if (dto.ServiceId is { } serviceId)
        {
            serviceName = await _db.Services.Where(s => s.Id == serviceId).Select(s => s.Name).FirstOrDefaultAsync();
            if (serviceName == null) return BadRequest(new { message = "Leistung nicht gefunden." });
        }

        var now = DateTime.UtcNow;
        var consultation = new NisvConsultation
        {
            TenantId = tenantId, CustomerId = customer.Id, Technology = technology,
            CustomerName = customer.FullName, CustomerBirthDate = birthDate,
            ServiceId = dto.ServiceId, ServiceName = serviceName,
            EmployeeId = dto.EmployeeId, ConsultantName = consultantName!,
            ConsultedAt = now,
            ExplainedProcedure = true, ExplainedRisks = true, ExplainedAlternatives = true,
            TreatmentPlan = plan,
            MedicalClarificationAdvised = dto.MedicalClarificationAdvised,
            MedicalClarificationNote = Clean(dto.MedicalClarificationNote, 2000),
            ContraindicationNotes = Clean(dto.ContraindicationNotes, 4000),
            Notes = Clean(dto.Notes, 4000),
            ConsentGiven = true, ConsentSignerName = signer, SignatureDataUrl = signature,
            DeleteAfter = NisvGate.DeleteAfter(now),
            CreatedAt = now, CreatedByUserId = CurrentUserId,
        };
        _db.NisvConsultations.Add(consultation);
        await _db.SaveChangesAsync();
        // Audit without any health detail — only who/what/when.
        await _audit.LogAsync("nisv.consultation_created", "NisvConsultation", consultation.Id.ToString(),
            $"Beratungsprotokoll {NisvGate.Label(technology)} für Kunde {customer.Id}", tenantId);
        return Ok(ToConsultationDto(consultation, includeSignature: false));
    }

    [HttpPost("consultations/{id:guid}/void")]
    public async Task<IActionResult> VoidConsultation(Guid id, [FromBody] VoidProtocolDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;
        var reason = Clean(dto.Reason, 500);
        if (reason == null) return BadRequest(new { message = "Bitte einen Grund für die Stornierung angeben." });

        var c = await _db.NisvConsultations.FirstOrDefaultAsync(x => x.Id == id);
        if (c == null) return NotFound(new { message = "Protokoll nicht gefunden." });
        if (c.VoidedAt != null) return Conflict(new { message = "Dieses Protokoll ist bereits storniert." });
        c.VoidedAt = DateTime.UtcNow;
        c.VoidReason = reason;
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.consultation_voided", "NisvConsultation", id.ToString(), reason, tenantId);
        return Ok(ToConsultationDto(c, includeSignature: false));
    }

    [HttpGet("treatments/{id:guid}")]
    public async Task<IActionResult> GetTreatment(Guid id)
    {
        var (_, deny) = RequireAdmin();
        if (deny != null) return deny;
        var r = await _db.NisvTreatmentRecords.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        return r == null ? NotFound(new { message = "Protokoll nicht gefunden." }) : Ok(ToTreatmentDto(r));
    }

    [HttpPost("treatments")]
    public async Task<IActionResult> CreateTreatment([FromBody] CreateTreatmentRecordDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;

        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == dto.CustomerId);
        if (customer == null) return NotFound(new { message = "Kunde nicht gefunden." });
        if (customer.MergedIntoCustomerId != null)
            return BadRequest(new { message = "Diese Kundenkarte wurde zusammengeführt. Bitte die zusammengeführte Karte verwenden." });
        if (!Enum.TryParse<NisvTechnology>(dto.Technology, out var technology))
            return BadRequest(new { message = "Bitte die Behandlungstechnik auswählen." });

        var consultation = await _db.NisvConsultations
            .Where(c => c.CustomerId == customer.Id && c.Technology == technology && c.VoidedAt == null)
            .OrderByDescending(c => c.ConsultedAt)
            .FirstOrDefaultAsync();
        if (consultation == null)
            return Conflict(new { message = $"Für {NisvGate.Label(technology)} liegt noch kein Beratungsprotokoll mit Einverständniserklärung vor. Bitte zuerst die Beratung dokumentieren." });

        if (!dto.DeviceCheckDone)
            return BadRequest(new { message = "Vor jeder Anwendung ist die Funktions- und Zustandsprüfung des Geräts vorgeschrieben (§ 3 Abs. 1 Nr. 4 NiSV)." });
        if (!dto.ContraindicationsChecked)
            return BadRequest(new { message = "Bitte bestätigen Sie, dass Ausschlusskriterien/Kontraindikationen geprüft wurden." });

        var treatedAt = DateTime.UtcNow;
        if (dto.TreatedAt is { } given)
        {
            var utc = given.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(given, DateTimeKind.Utc) : given.ToUniversalTime();
            if (utc > DateTime.UtcNow.AddMinutes(5)) return BadRequest(new { message = "Der Behandlungszeitpunkt darf nicht in der Zukunft liegen." });
            treatedAt = utc;
        }

        if (dto.EmployeeId is not { } employeeId)
            return BadRequest(new { message = "Bitte die behandelnde Person auswählen." });
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == employeeId);
        if (employee == null) return BadRequest(new { message = "Mitarbeiter:in nicht gefunden." });
        var qualified = await NisvRules.QualifiedEmployeeIdsAsync(_db, tenantId, technology, DateOnly.FromDateTime(treatedAt));
        if (!qualified.Contains(employee.Id))
            return BadRequest(new { message = $"{employee.Name} hat für {NisvGate.Label(technology)} keinen gültigen Fachkunde-Nachweis. Ohne Fachkunde darf nach der NiSV nicht behandelt werden." });

        NisvDevice? device = null;
        if (dto.DeviceId is { } deviceId)
        {
            device = await _db.NisvDevices.FirstOrDefaultAsync(d => d.Id == deviceId);
            if (device == null) return BadRequest(new { message = "Gerät nicht gefunden." });
            if (device.Technology != technology) return BadRequest(new { message = "Das gewählte Gerät passt nicht zur Behandlungstechnik." });
            if (device.DecommissionedOn != null && device.DecommissionedOn <= DateOnly.FromDateTime(treatedAt))
                return BadRequest(new { message = "Das gewählte Gerät ist außer Betrieb." });
        }

        string? serviceName = null;
        Guid? serviceId = dto.ServiceId;
        if (dto.BookingId is { } bookingId)
        {
            var booking = await _db.Bookings.Include(b => b.Service).FirstOrDefaultAsync(b => b.Id == bookingId);
            if (booking == null || booking.CustomerId != customer.Id)
                return BadRequest(new { message = "Der Termin gehört nicht zu dieser Kundin/diesem Kunden." });
            serviceId = booking.ServiceId;
            serviceName = booking.Service.Name;
        }
        else if (serviceId is { } sid)
        {
            serviceName = await _db.Services.Where(s => s.Id == sid).Select(s => s.Name).FirstOrDefaultAsync();
            if (serviceName == null) return BadRequest(new { message = "Leistung nicht gefunden." });
        }

        var now = DateTime.UtcNow;
        var record = new NisvTreatmentRecord
        {
            TenantId = tenantId, CustomerId = customer.Id, Technology = technology, ConsultationId = consultation.Id,
            CustomerName = customer.FullName, BookingId = dto.BookingId, ServiceId = serviceId, ServiceName = serviceName,
            EmployeeId = employee.Id, OperatorName = employee.Name, DeviceId = device?.Id, DeviceName = device?.Name,
            TreatedAt = treatedAt,
            BodyArea = Clean(dto.BodyArea, 200), SkinType = Clean(dto.SkinType, 100), Parameters = Clean(dto.Parameters, 2000),
            DeviceCheckDone = true, ContraindicationsChecked = true, TestPatch = dto.TestPatch,
            SkinReaction = Clean(dto.SkinReaction, 2000), Notes = Clean(dto.Notes, 4000),
            DeleteAfter = NisvGate.DeleteAfter(now),
            CreatedAt = now, CreatedByUserId = CurrentUserId,
        };
        _db.NisvTreatmentRecords.Add(record);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.treatment_recorded", "NisvTreatmentRecord", record.Id.ToString(),
            $"Behandlungsprotokoll {NisvGate.Label(technology)} für Kunde {customer.Id}", tenantId);
        return Ok(ToTreatmentDto(record));
    }

    [HttpPost("treatments/{id:guid}/void")]
    public async Task<IActionResult> VoidTreatment(Guid id, [FromBody] VoidProtocolDto dto)
    {
        var (tenantId, deny) = await RequireWritableAsync();
        if (deny != null) return deny;
        var reason = Clean(dto.Reason, 500);
        if (reason == null) return BadRequest(new { message = "Bitte einen Grund für die Stornierung angeben." });

        var r = await _db.NisvTreatmentRecords.FirstOrDefaultAsync(x => x.Id == id);
        if (r == null) return NotFound(new { message = "Protokoll nicht gefunden." });
        if (r.VoidedAt != null) return Conflict(new { message = "Dieses Protokoll ist bereits storniert." });
        r.VoidedAt = DateTime.UtcNow;
        r.VoidReason = reason;
        await _db.SaveChangesAsync();
        await _audit.LogAsync("nisv.treatment_voided", "NisvTreatmentRecord", id.ToString(), reason, tenantId);
        return Ok(ToTreatmentDto(r));
    }

    /// <summary>The documenting person: an employee (name snapshot) or a free-text name (e.g. the owner without employee record).</summary>
    private async Task<(string? name, string? error)> ResolvePersonAsync(Guid? employeeId, string? freeTextName)
    {
        if (employeeId is { } id)
        {
            var name = await _db.Employees.Where(e => e.Id == id).Select(e => e.Name).FirstOrDefaultAsync();
            return name == null ? (null, "Mitarbeiter:in nicht gefunden.") : (name, null);
        }
        var cleaned = Clean(freeTextName, 200);
        return cleaned == null ? (null, "Bitte die beratende Person angeben.") : (cleaned, null);
    }
}

public record UpdateNisvSettingsDto(bool Enabled);
public record SetServiceTechnologyDto(string? Technology);
public record SaveQualificationDto(Guid EmployeeId, string Technology, string CertifiedOn, string? ValidUntil,
    string? CertificationBody, string? CertificateNumber, string? Notes);
public record SaveDeviceDto(string Technology, string Name, string? Manufacturer, string? Model, string? SerialNumber,
    string? Location, string? InstalledOn, string? ReportedToAuthorityOn, string? AuthorityName, string? DecommissionedOn);
public record CreateDeviceLogEntryDto(string Type, string OccurredOn, string Description, string? PerformedBy, Guid? EmployeeId);
public record CreateConsultationDto(Guid CustomerId, string Technology, Guid? ServiceId, Guid? EmployeeId, string? ConsultantName,
    string? CustomerBirthDate, bool ExplainedProcedure, bool ExplainedRisks, bool ExplainedAlternatives, string? TreatmentPlan,
    bool MedicalClarificationAdvised, string? MedicalClarificationNote, string? ContraindicationNotes, string? Notes,
    bool ConsentGiven, string? ConsentSignerName, string? SignatureDataUrl);
public record CreateTreatmentRecordDto(Guid CustomerId, string Technology, Guid? BookingId, Guid? ServiceId, Guid? EmployeeId,
    Guid? DeviceId, DateTime? TreatedAt, string? BodyArea, string? SkinType, string? Parameters, bool DeviceCheckDone,
    bool ContraindicationsChecked, bool TestPatch, string? SkinReaction, string? Notes);
public record VoidProtocolDto(string? Reason);
