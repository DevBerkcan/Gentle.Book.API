// Controllers/PublicController.cs
// Public endpoints for the booking widget (no auth required).
using GentleBook.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Controllers;

[ApiController]
[Route("api/booking")]
[AllowAnonymous]
public class PublicController : ControllerBase
{
    private readonly GentleBookDbContext _db;

    public PublicController(GentleBookDbContext db)
    {
        _db = db;
    }

    /// <summary>Verifies a customer's email via double opt-in token.</summary>
    [HttpGet("/api/public/verify-email")]
    public async Task<IActionResult> VerifyEmail([FromQuery] string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return BadRequest(new { message = "Token fehlt." });

        var customer = await _db.Customers
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.EmailVerificationToken == token
                                   && c.EmailVerificationTokenExpiry > DateTime.UtcNow);

        if (customer == null)
            return BadRequest(new { message = "Link ungültig oder abgelaufen." });

        customer.IsEmailVerified = true;
        customer.ConsentGivenAt = DateTime.UtcNow;
        customer.EmailVerificationToken = null;
        customer.EmailVerificationTokenExpiry = null;
        await _db.SaveChangesAsync();

        return Ok(new { message = "E-Mail erfolgreich bestätigt. Vielen Dank!" });
    }

    // ── Terminerinnerungen: Double-Opt-In bestätigen / abmelden ─────────────
    // The links in the emails open a frontend page (/email-preferences) that calls these.
    // State changes are POST on purpose: mail scanners prefetch GET links and must not
    // confirm or unsubscribe on the customer's behalf.

    public record EmailPreferenceTokenDto(string Token);

    private async Task<(GentleBook.Api.Data.Entities.Customer? customer, string studioName)> FindByMarketingTokenAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64) return (null, "");
        var customer = await _db.Customers.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.MarketingToken == token);
        if (customer == null) return (null, "");
        var studio = await _db.TenantSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == customer.TenantId).Select(x => x.CompanyName).FirstOrDefaultAsync()
            ?? await _db.Tenants.IgnoreQueryFilters().Where(t => t.Id == customer.TenantId).Select(t => t.Name).FirstOrDefaultAsync()
            ?? "";
        return (customer, studio);
    }

    [HttpGet("/api/public/email-preferences")]
    public async Task<IActionResult> GetEmailPreferences([FromQuery] string token)
    {
        var (customer, studio) = await FindByMarketingTokenAsync(token);
        if (customer == null) return NotFound(new { message = "Link ungültig oder nicht mehr gültig." });
        return Ok(new { studioName = studio, state = Services.CustomerMarketingRules.ConsentState(customer) });
    }

    [HttpPost("/api/public/email-preferences/confirm")]
    public async Task<IActionResult> ConfirmEmailPreferences([FromBody] EmailPreferenceTokenDto dto)
    {
        var (customer, studio) = await FindByMarketingTokenAsync(dto.Token);
        if (customer == null) return NotFound(new { message = "Link ungültig oder nicht mehr gültig." });
        if (customer.MarketingConsentAt == null)
        {
            // Only a pending request can be confirmed — a customer who unsubscribed later must
            // tick the box again at a new booking (an old confirm link must not re-subscribe them).
            if (Services.CustomerMarketingRules.ConsentState(customer) != "Pending")
                return Conflict(new { message = "Diese Bestätigung ist nicht mehr gültig.", studioName = studio });
            Services.CustomerMarketingRules.Confirm(customer, Services.CustomerMarketingRules.SourceOnline, DateTime.UtcNow);
            await _db.SaveChangesAsync();
        }
        return Ok(new { studioName = studio, state = "Confirmed" });
    }

    [HttpPost("/api/public/email-preferences/unsubscribe")]
    public async Task<IActionResult> UnsubscribeEmailPreferences([FromBody] EmailPreferenceTokenDto dto)
    {
        var (customer, studio) = await FindByMarketingTokenAsync(dto.Token);
        if (customer == null) return NotFound(new { message = "Link ungültig oder nicht mehr gültig." });
        Services.CustomerMarketingRules.OptOut(customer, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        return Ok(new { studioName = studio, state = "OptedOut" });
    }

    /// <summary>Diagnostics — no DB required.</summary>
    [HttpGet("ping")]
    public IActionResult Ping() => Ok(new { ok = true, time = DateTime.UtcNow });

    /// <summary>Returns public branding info for the booking widget.</summary>
    [HttpGet("{slug}/info")]
    public async Task<IActionResult> GetTenantInfo(string slug)
    {
        try
        {
            var tenant = await _db.Tenants
                .Include(t => t.Settings)
                .Include(t => t.Subscription)
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Slug == slug);

            if (tenant == null) return NotFound();
            if (!tenant.IsActive || tenant.Subscription?.IsAccessAllowed != true)
            {
                return StatusCode(StatusCodes.Status423Locked, new
                {
                    message = "Diese Buchungsseite ist derzeit nicht verfügbar.",
                    reason = "subscription_inactive"
                });
            }

            return Ok(new
            {
                tenant.Name,
                CompanyName = tenant.Settings?.CompanyName ?? tenant.Name,
                tenant.Slug,
                PrimaryColor = tenant.Settings?.PrimaryColor,
                Tagline = tenant.Settings?.Tagline,
                WelcomeMessage = tenant.Settings?.WelcomeMessage,
                IndustryType = tenant.IndustryType.ToString(),
                LogoUrl = tenant.Settings?.LogoUrl,
                LinktreeStyle = tenant.Settings?.LinktreeStyle ?? "gradient",
                LinktreeConfig = tenant.Settings?.LinktreeConfig,
                Address = tenant.Settings?.Address,
                // Studio-specific legal links (LEGAL_AUDIT_2026-09-06.md) — null when the studio
                // hasn't set its own, so the frontend falls back to GentleBook's generic pages.
                PrivacyUrl = tenant.Settings?.PrivacyUrl,
                ImprintUrl = tenant.Settings?.ImprintUrl,
                // Show the optional "Terminerinnerungen per E-Mail" checkbox (RecallGate: Pro/Agency/Trial).
                RemindersOptIn = Configuration.RecallGate.IsAllowed(tenant.Subscription?.Plan ?? Data.Entities.SubscriptionPlan.Trial),
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { message = ex.Message, inner = ex.InnerException?.Message });
        }
    }

    /// <summary>Returns active profile links for the Linktree page.</summary>
    [HttpGet("{slug}/links")]
    public async Task<IActionResult> GetTenantLinks(string slug)
    {
        var tenant = await _db.Tenants
            .Include(t => t.Subscription)
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Slug == slug);

        if (tenant == null) return NotFound();
        if (!tenant.IsActive || tenant.Subscription?.IsAccessAllowed != true)
            return StatusCode(StatusCodes.Status423Locked, new { message = "Diese Buchungsseite ist derzeit nicht verfügbar.", reason = "subscription_inactive" });

        var links = await _db.TenantLinks
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(l => l.TenantId == tenant.Id && l.IsActive)
            .OrderBy(l => l.DisplayOrder)
            .Select(l => new { l.Id, l.Title, l.Url, l.IconType, l.DisplayOrder })
            .ToListAsync();

        return Ok(links);
    }
}
