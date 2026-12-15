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
/// Kundenpflege for studio admins:
///  - Kundenakte: full visit history with a treatment note per appointment
///  - Einwilligung für Erinnerungs-E-Mails (record / revoke at the desk)
///  - "Kunden erinnern": who is due according to their rhythm, and sending the reminder
///    (only to customers with confirmed consent — see CustomerMarketingRules).
/// </summary>
[ApiController]
[Route("api/customer-care")]
[Authorize]
public class CustomerCareController : ControllerBase
{
    private readonly GentleBookDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly AuditService _audit;
    private readonly IBackgroundJobClient _jobs;

    public CustomerCareController(GentleBookDbContext db, ITenantContext tenantContext, AuditService audit, IBackgroundJobClient jobs)
    {
        _db = db;
        _tenantContext = tenantContext;
        _audit = audit;
        _jobs = jobs;
    }

    private string? Role => JwtService.GetRole(User);
    private bool IsAnyAdmin => Role is "TenantAdmin" or "SuperAdmin" or "LocationAdmin";

    private (Guid tenantId, IActionResult? deny) RequireAdmin()
    {
        if (_tenantContext.TenantId is not { } tenantId)
            return (Guid.Empty, Unauthorized(new { message = "Kein Tenant im Token" }));
        return IsAnyAdmin ? (tenantId, null) : (tenantId, Forbid());
    }

    /// <summary>Admin + plan check for everything belonging to "Kunden erinnern" (RecallGate).</summary>
    private async Task<(Guid tenantId, IActionResult? deny)> RequireRecallAsync()
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return (tenantId, deny);
        var plan = await RecallGate.GetPlanAsync(_db, tenantId);
        if (RecallGate.IsAllowed(plan)) return (tenantId, null);
        return (tenantId, StatusCode(402, new
        {
            message = RecallGate.UpgradeMessage,
            feature = RecallGate.FeatureKey,
            upgrade = true,
            currentPlan = PlanLimits.Get(plan).DisplayName,
            requiredPlan = PlanLimits.Get(SubscriptionPlan.Professional).DisplayName,
        }));
    }

    private static (DateOnly today, TimeOnly now) StudioNow() => CustomerMarketingRules.StudioNow();

    // ── Kundenakte ────────────────────────────────────────────────

    [HttpGet("customers/{id:guid}/record")]
    public async Task<IActionResult> GetRecord(Guid id)
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return deny;

        var customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId);
        if (customer == null) return NotFound(new { message = "Kunde nicht gefunden" });

        var bookings = await _db.Bookings.AsNoTracking()
            .Where(b => b.CustomerId == id)
            .OrderByDescending(b => b.BookingDate).ThenByDescending(b => b.StartTime)
            .Select(b => new
            {
                b.Id, b.BookingDate, b.StartTime, b.EndTime, b.Status, b.CustomerNotes, b.AdminNotes, b.ServiceId,
                ServiceName = b.Service != null ? b.Service.Name : "Leistung gelöscht",
                Price = b.PriceOverride ?? (b.Service != null ? b.Service.Price : 0),
                Currency = b.Service != null ? b.Service.Currency : "EUR",
                EmployeeName = b.Employee != null ? b.Employee.Name : null,
            })
            .ToListAsync();

        var recall = await ComputeRecallAsync(tenantId, new[] { customer });
        var info = recall[customer.Id];

        return Ok(new
        {
            customerId = customer.Id,
            completedVisits = bookings.Count(b => b.Status == BookingStatus.Completed),
            remindersAvailable = await RecallGate.IsAllowedAsync(_db, tenantId),
            marketing = new
            {
                state = CustomerMarketingRules.ConsentState(customer),
                consentAt = customer.MarketingConsentAt,
                source = customer.MarketingConsentSource,
                requestedAt = customer.MarketingConsentRequestedAt,
                optOutAt = customer.MarketingOptOutAt,
                lastRecallSentAt = customer.LastRecallSentAt,
                hasEmail = !string.IsNullOrWhiteSpace(customer.Email),
            },
            recall = new { info.LastVisit, info.LastServiceName, info.IntervalWeeks, info.DueOn, info.Status },
            visits = bookings.Select(b => new
            {
                b.Id,
                bookingNumber = Booking.GenerateBookingNumber(b.BookingDate, b.Id),
                date = b.BookingDate.ToString("yyyy-MM-dd"),
                startTime = b.StartTime.ToString("HH:mm"),
                endTime = b.EndTime.ToString("HH:mm"),
                status = b.Status.ToString(),
                b.ServiceName, b.EmployeeName, b.Price, b.Currency,
                b.CustomerNotes, b.AdminNotes,
            }),
        });
    }

    public record UpdateTreatmentNoteDto(string? AdminNotes);

    [HttpPut("customers/{customerId:guid}/visits/{bookingId:guid}/note")]
    public async Task<IActionResult> UpdateTreatmentNote(Guid customerId, Guid bookingId, [FromBody] UpdateTreatmentNoteDto dto)
    {
        var (tenantId, deny) = RequireAdmin();
        if (deny != null) return deny;

        var booking = await _db.Bookings.FirstOrDefaultAsync(b => b.Id == bookingId && b.CustomerId == customerId && b.TenantId == tenantId);
        if (booking == null) return NotFound(new { message = "Termin nicht gefunden" });

        var note = dto.AdminNotes?.Trim();
        if (note is { Length: > 4000 }) return BadRequest(new { message = "Die Notiz darf höchstens 4000 Zeichen lang sein." });
        booking.AdminNotes = string.IsNullOrEmpty(note) ? null : note;
        booking.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { booking.Id, adminNotes = booking.AdminNotes });
    }

    // ── Einwilligung (im Studio erfasst / widerrufen) ─────────────

    public record SetMarketingConsentDto(bool Given);

    [HttpPut("customers/{id:guid}/marketing-consent")]
    public async Task<IActionResult> SetMarketingConsent(Guid id, [FromBody] SetMarketingConsentDto dto)
    {
        var (tenantId, deny) = await RequireRecallAsync();
        if (deny != null) return deny;

        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId && c.MergedIntoCustomerId == null);
        if (customer == null) return NotFound(new { message = "Kunde nicht gefunden" });

        if (dto.Given)
        {
            if (string.IsNullOrWhiteSpace(customer.Email))
                return BadRequest(new { message = "Bitte zuerst eine E-Mail-Adresse beim Kunden hinterlegen." });
            CustomerMarketingRules.Confirm(customer, CustomerMarketingRules.SourceStudio, DateTime.UtcNow);
        }
        else
        {
            CustomerMarketingRules.OptOut(customer, DateTime.UtcNow);
        }
        await _db.SaveChangesAsync();
        await _audit.LogAsync(dto.Given ? "customer.marketing_consent.recorded" : "customer.marketing_consent.revoked",
            "Customer", customer.Id.ToString(),
            dto.Given ? "Einwilligung in Terminerinnerungen im Studio erfasst" : "Einwilligung in Terminerinnerungen widerrufen", tenantId);

        return Ok(new { state = CustomerMarketingRules.ConsentState(customer), consentAt = customer.MarketingConsentAt, source = customer.MarketingConsentSource });
    }

    // ── Kunden erinnern ───────────────────────────────────────────

    private Task<Dictionary<Guid, CustomerMarketingRules.RecallInfo>> ComputeRecallAsync(Guid tenantId, IReadOnlyCollection<Customer> customers)
    {
        var (today, now) = StudioNow();
        return CustomerMarketingRules.ComputeForCustomersAsync(_db, tenantId, customers, today, now);
    }

    /// <summary>filter: due (default) | reminded | upcoming | notyet | all</summary>
    [HttpGet("recall")]
    public async Task<IActionResult> GetRecallList([FromQuery] string? filter, [FromQuery] string? search,
        [FromQuery] bool onlyWithConsent = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        var (tenantId, deny) = await RequireRecallAsync();
        if (deny != null) return deny;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var query = _db.Customers.AsNoTracking().Where(c => c.TenantId == tenantId && c.MergedIntoCustomerId == null);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(c => c.FirstName.ToLower().Contains(term) || c.LastName.ToLower().Contains(term)
                                     || (c.Email != null && c.Email.ToLower().Contains(term)));
        }
        if (onlyWithConsent) query = query.Where(c => c.MarketingConsentAt != null && c.Email != null);

        var customers = await query.ToListAsync();
        var recall = await ComputeRecallAsync(tenantId, customers);

        var wanted = (filter ?? "due").ToLowerInvariant();
        var rows = customers
            .Select(c => (c, r: recall[c.Id]))
            .Where(x => x.r.Status != "NoVisit")
            .Where(x => wanted switch
            {
                "all" => true,
                "reminded" => x.r.Status == "Reminded",
                "upcoming" => x.r.Status == "Upcoming",
                "notyet" => x.r.Status == "NotYet",
                _ => x.r.Status == "Due",
            })
            .OrderBy(x => x.r.DueOn ?? DateOnly.MaxValue)
            .ToList();

        var counts = customers.Select(c => recall[c.Id].Status).GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        var dueTotal = counts.GetValueOrDefault("Due");
        var dueMailable = customers.Count(c => recall[c.Id].Status == "Due" && CustomerMarketingRules.IsMailable(c));

        var (today, _) = StudioNow();
        return Ok(new
        {
            totalCount = rows.Count,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling(rows.Count / (double)pageSize),
            summary = new
            {
                due = dueTotal,
                dueWithConsent = dueMailable,
                reminded = counts.GetValueOrDefault("Reminded"),
                upcoming = counts.GetValueOrDefault("Upcoming"),
                notYet = counts.GetValueOrDefault("NotYet"),
            },
            items = rows.Skip((page - 1) * pageSize).Take(pageSize).Select(x => new
            {
                customerId = x.c.Id,
                name = (x.c.FirstName + " " + x.c.LastName).Trim(),
                email = x.c.Email,
                phone = x.c.Phone,
                lastVisit = x.r.LastVisit,
                lastServiceName = x.r.LastServiceName,
                intervalWeeks = x.r.IntervalWeeks,
                dueOn = x.r.DueOn?.ToString("yyyy-MM-dd"),
                overdueDays = x.r.DueOn is { } d && d < today ? today.DayNumber - d.DayNumber : 0,
                status = x.r.Status,
                consent = CustomerMarketingRules.ConsentState(x.c),
                canEmail = CustomerMarketingRules.IsMailable(x.c),
                lastRecallSentAt = x.c.LastRecallSentAt,
            }),
        });
    }

    public record SendRecallDto(List<Guid> CustomerIds);

    [HttpPost("recall/send")]
    public async Task<IActionResult> SendRecall([FromBody] SendRecallDto dto)
    {
        var (tenantId, deny) = await RequireRecallAsync();
        if (deny != null) return deny;

        var ids = (dto.CustomerIds ?? new()).Distinct().ToList();
        if (ids.Count == 0) return BadRequest(new { message = "Bitte mindestens einen Kunden auswählen." });
        if (ids.Count > CustomerMarketingRules.MaxRecipientsPerSend)
            return BadRequest(new { message = $"Bitte höchstens {CustomerMarketingRules.MaxRecipientsPerSend} Kunden auf einmal auswählen." });

        var customers = await _db.Customers.Where(c => c.TenantId == tenantId && ids.Contains(c.Id)).ToListAsync();
        var mailable = customers.Where(CustomerMarketingRules.IsMailable).ToList();
        // Guard against double clicks / a second admin: nobody gets two reminders within 7 days.
        var cutoff = DateTime.UtcNow.AddDays(-7);
        var toSend = mailable.Where(c => c.LastRecallSentAt == null || c.LastRecallSentAt < cutoff).ToList();

        var now = DateTime.UtcNow;
        foreach (var c in toSend) c.LastRecallSentAt = now;
        await _db.SaveChangesAsync();
        foreach (var c in toSend)
            _jobs.Enqueue<EmailService>(s => s.SendRecallEmailAsync(c.Id));

        if (toSend.Count > 0)
            await _audit.LogAsync("customer.recall.sent", "Customer", null,
                $"Terminerinnerung an {toSend.Count} Kunden versendet", tenantId);

        return Ok(new
        {
            queued = toSend.Count,
            skippedNoConsent = customers.Count - mailable.Count,
            skippedRecentlyReminded = mailable.Count - toSend.Count,
            notFound = ids.Count - customers.Count,
        });
    }

    // ── Einstellungen: Rhythmus ───────────────────────────────────

    [HttpGet("recall/settings")]
    public async Task<IActionResult> GetRecallSettings()
    {
        var (tenantId, deny) = await RequireRecallAsync();
        if (deny != null) return deny;

        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);
        var services = await _db.Services.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.Category.DisplayOrder).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, s.IsActive, categoryName = s.Category.Name, intervalWeeks = s.RecallIntervalWeeks })
            .ToListAsync();
        return Ok(new
        {
            defaultWeeks = settings?.RecallDefaultWeeks ?? 6,
            emailText = settings?.RecallEmailText,
            autoSend = settings?.RecallAutoSend ?? false,
            autoSendMaxOverdueDays = RecallAutoSendService.MaxOverdueDays,
            aiPersonalize = settings?.RecallAiPersonalize ?? false,
            aiAvailable = await AiAvailableAsync(tenantId),
            services,
        });
    }

    public record UpdateRecallSettingsDto(int DefaultWeeks, string? EmailText, bool? AutoSend = null, bool? AiPersonalize = null);

    /// <summary>AI-written reminders: plan Pro/Agency (RecallGate.IsAiAllowed) and an OpenAI key configured.</summary>
    private async Task<bool> AiAvailableAsync(Guid tenantId)
    {
        var generator = HttpContext?.RequestServices?.GetService<Services.AI.RecallTextGenerator>();
        return generator is { IsConfigured: true } && RecallGate.IsAiAllowed(await RecallGate.GetPlanAsync(_db, tenantId));
    }

    [HttpPut("recall/settings")]
    public async Task<IActionResult> UpdateRecallSettings([FromBody] UpdateRecallSettingsDto dto)
    {
        var (tenantId, deny) = await RequireRecallAsync();
        if (deny != null) return deny;
        if (dto.DefaultWeeks < CustomerMarketingRules.MinIntervalWeeks || dto.DefaultWeeks > CustomerMarketingRules.MaxIntervalWeeks)
            return BadRequest(new { message = $"Der Rhythmus muss zwischen {CustomerMarketingRules.MinIntervalWeeks} und {CustomerMarketingRules.MaxIntervalWeeks} Wochen liegen." });
        var text = dto.EmailText?.Trim();
        if (text is { Length: > 2000 }) return BadRequest(new { message = "Der Text darf höchstens 2000 Zeichen lang sein." });

        if (dto.AiPersonalize == true && !RecallGate.IsAiAllowed(await RecallGate.GetPlanAsync(_db, tenantId)))
            return StatusCode(402, new
            {
                message = "Persönliche KI-Erinnerungen sind in den Tarifen Pro und Agency enthalten.",
                feature = "recall_ai",
                upgrade = true,
            });

        var settings = await _db.TenantSettings.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (settings == null) return NotFound();
        settings.RecallDefaultWeeks = dto.DefaultWeeks;
        if (dto.AiPersonalize is { } aiPersonalize) settings.RecallAiPersonalize = aiPersonalize;
        settings.RecallEmailText = string.IsNullOrEmpty(text) ? null : text;
        var autoSendChanged = dto.AutoSend is { } auto && auto != settings.RecallAutoSend;
        if (dto.AutoSend is { } autoSend) settings.RecallAutoSend = autoSend;
        settings.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        if (autoSendChanged)
            await _audit.LogAsync(settings.RecallAutoSend ? "customer.recall.auto_send.enabled" : "customer.recall.auto_send.disabled",
                "TenantSettings", settings.Id.ToString(),
                settings.RecallAutoSend ? "Automatischer Versand der Terminerinnerungen eingeschaltet" : "Automatischer Versand der Terminerinnerungen ausgeschaltet", tenantId);
        return Ok(new { defaultWeeks = settings.RecallDefaultWeeks, emailText = settings.RecallEmailText, autoSend = settings.RecallAutoSend, aiPersonalize = settings.RecallAiPersonalize });
    }

    public record PreviewRecallDto(Guid? CustomerId);

    /// <summary>
    /// Example of a reminder for one customer (given, or the most overdue one with a past visit) —
    /// written by the AI when available, so the studio can see what customers would receive.
    /// Nothing is sent.
    /// </summary>
    [HttpPost("recall/preview")]
    public async Task<IActionResult> PreviewRecall([FromBody] PreviewRecallDto dto)
    {
        var (tenantId, deny) = await RequireRecallAsync();
        if (deny != null) return deny;

        Customer? customer;
        if (dto.CustomerId is { } id)
        {
            customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId);
        }
        else
        {
            var lastVisits = await _db.Bookings.AsNoTracking()
                .Where(b => b.TenantId == tenantId && b.Status == BookingStatus.Completed)
                .GroupBy(b => b.CustomerId)
                .Select(g => new { CustomerId = g.Key, Last = g.Max(b => b.BookingDate) })
                .OrderBy(x => x.Last)
                .Take(1)
                .ToListAsync();
            var pickId = lastVisits.FirstOrDefault()?.CustomerId;
            customer = pickId == null ? null : await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == pickId);
        }
        if (customer == null)
            return NotFound(new { message = "Für die Vorschau braucht es mindestens einen Kunden mit abgeschlossenem Termin." });

        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId);
        var settings = await _db.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);
        var email = HttpContext.RequestServices.GetRequiredService<EmailService>();
        var composed = await email.ComposeRecallAsync(customer, tenant, settings, useAi: await AiAvailableAsync(tenantId), HttpContext.RequestAborted);

        return Ok(new
        {
            customerName = (customer.FirstName + " " + customer.LastName).Trim(),
            greeting = $"Hallo {customer.FirstName},",
            subject = composed.Subject,
            intro = composed.Intro,
            studioText = settings?.RecallEmailText,
            isAi = composed.IsAi,
        });
    }

    public record SetServiceIntervalDto(int? Weeks);

    [HttpPut("recall/services/{id:guid}")]
    public async Task<IActionResult> SetServiceInterval(Guid id, [FromBody] SetServiceIntervalDto dto)
    {
        var (tenantId, deny) = await RequireRecallAsync();
        if (deny != null) return deny;
        if (dto.Weeks is { } w && (w < CustomerMarketingRules.MinIntervalWeeks || w > CustomerMarketingRules.MaxIntervalWeeks))
            return BadRequest(new { message = $"Der Rhythmus muss zwischen {CustomerMarketingRules.MinIntervalWeeks} und {CustomerMarketingRules.MaxIntervalWeeks} Wochen liegen." });

        var service = await _db.Services.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId);
        if (service == null) return NotFound(new { message = "Leistung nicht gefunden" });
        service.RecallIntervalWeeks = dto.Weeks;
        service.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { service.Id, intervalWeeks = service.RecallIntervalWeeks });
    }
}
