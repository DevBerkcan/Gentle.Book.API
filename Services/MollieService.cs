using System.Text.Json;
using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Options;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GentleBook.Api.Services;

public record MollieFlowResult(bool Success, string? Error, string? CheckoutUrl);

// Orchestrates DB state + MollieClient calls. Scoped — used directly by controllers/webhook,
// each within a single request's DbContext lifetime. The Hangfire-invoked reconciliation logic
// lives separately in MollieReconciliationJob (singleton, its own IServiceScopeFactory-based
// scope per run) so this class never has to reconcile the Scoped-vs-Singleton DbContext wrinkle.
public class MollieService
{
    private readonly GentleBookDbContext _db;
    private readonly MollieClient _mollie;
    private readonly IOptions<MollieOptions> _options;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly AuditService _audit;
    private readonly EmailService _emailService;
    private readonly ILogger<MollieService> _logger;

    public MollieService(
        GentleBookDbContext db,
        MollieClient mollie,
        IOptions<MollieOptions> options,
        IBackgroundJobClient backgroundJobClient,
        AuditService audit,
        EmailService emailService,
        ILogger<MollieService> logger)
    {
        _db = db;
        _mollie = mollie;
        _options = options;
        _backgroundJobClient = backgroundJobClient;
        _audit = audit;
        _emailService = emailService;
        _logger = logger;
    }

    public async Task<MollieFlowResult> StartMandateFlowAsync(
        Guid tenantId, string plan, string? interval = null, Guid actorUserId = default, bool businessConfirmed = false)
    {
        var intervalEnum = Enum.TryParse<SubscriptionInterval>(interval, out var parsedInterval)
            ? parsedInterval
            : SubscriptionInterval.Monthly;

        var tenant = await _db.Tenants.Include(t => t.Settings).FirstOrDefaultAsync(t => t.Id == tenantId);
        if (tenant?.Settings == null)
            return new MollieFlowResult(false, "Tenant nicht gefunden.", null);

        if (!tenant.Settings.HasCompleteBillingProfile)
            return new MollieFlowResult(false, "Bitte zuerst die Rechnungsadresse (Firma, Straße, PLZ, Ort, Land) in den Einstellungen vervollständigen.", null);

        if (!Enum.TryParse<SubscriptionPlan>(plan, out var planEnum) || planEnum == SubscriptionPlan.Trial)
            return new MollieFlowResult(false, "Ungültiger Plan.", null);

        var sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (planEnum == SubscriptionPlan.Agency && sub != null)
        {
            var acceptedOffer = await _db.SubscriptionRequests.FirstOrDefaultAsync(r =>
                r.TenantId == tenantId && r.RequestedPlan == "Agency" && r.Status == "Accepted" &&
                r.AcceptedInterval == intervalEnum && r.AcceptedPrice != null &&
                (r.OfferExpiresAt == null || r.OfferExpiresAt >= DateTime.UtcNow));
            var negotiatedPrice = intervalEnum == SubscriptionInterval.Yearly
                ? sub.NegotiatedAnnualPrice
                : sub.NegotiatedMonthlyPrice;
            if (acceptedOffer == null || negotiatedPrice == null || negotiatedPrice <= 0)
                return new MollieFlowResult(false, "Bitte nehmen Sie zuerst das konkrete Agency-Angebot an.", null);
        }
        if (sub == null)
            return new MollieFlowResult(false, "Kein Abonnement gefunden.", null);

        // Fail closed (LEGAL_AUDIT_2026-09-06.md BLOCKER): no real paid checkout may proceed
        // until an actual, reviewed legal-text version has been registered for all three
        // documents — not a version-constant string, an actual immutable LegalDocument row. See
        // SuperAdminController's legal-documents endpoints for how these get registered. This is
        // deliberately not auto-seeded from any draft text (gentlebook-website's
        // src/content/legal/documents.ts is explicitly marked "Editorial drafts only... never use
        // this mutable module as historical acceptance evidence" and is still full of unfilled
        // [PLATZHALTER] — registering it as-is would be worse than the gap this closes).
        var termsDoc = await GetLatestLegalDocumentAsync(LegalDocumentType.Terms);
        var privacyDoc = await GetLatestLegalDocumentAsync(LegalDocumentType.Privacy);
        var dpaDoc = await GetLatestLegalDocumentAsync(LegalDocumentType.Dpa);
        if (termsDoc == null || privacyDoc == null || dpaDoc == null)
        {
            _logger.LogError("Mollie checkout blocked for Tenant {TenantId}: no released legal documents registered yet.", tenantId);
            return new MollieFlowResult(false, "Der Vertragsabschluss ist derzeit nicht möglich. Bitte kontaktieren Sie den Support.", null);
        }

        if (!string.IsNullOrEmpty(sub.MollieSubscriptionId) && sub.Status != SubscriptionStatus.Cancelled)
            return new MollieFlowResult(false, "Es besteht bereits ein aktives Mollie-Abonnement.", null);

        // If there's an unresolved in-flight first payment, re-check it instead of creating a new one.
        if (!string.IsNullOrEmpty(sub.LastMolliePaymentId))
        {
            var pending = await _mollie.GetPaymentAsync(sub.LastMolliePaymentId);
            if (pending.Status is "open" or "pending")
                return new MollieFlowResult(false, "Es läuft bereits ein Zahlungsvorgang für dieses Abonnement. Bitte schließe diesen zuerst ab oder warte kurz.", null);

            // The payment already succeeded at Mollie but never got processed locally (e.g. a
            // dropped/missed webhook) — self-heal right here instead of letting a second
            // mandate/first-payment be created for the same customer, which would risk a
            // real double SEPA charge.
            if (pending.IsPaid && string.IsNullOrEmpty(sub.MollieSubscriptionId))
            {
                await ProcessPaymentEventAsync(pending);
                if (!string.IsNullOrEmpty(sub.MollieSubscriptionId))
                    return new MollieFlowResult(false, "Dein Abonnement wurde soeben aktiviert. Bitte lade die Seite neu.", null);
            }
        }

        // Starting the Mollie flow supersedes any pending manual request.
        var pendingManual = await _db.SubscriptionRequests
            .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.Status == "Pending");
        if (pendingManual != null)
        {
            pendingManual.Status = "Superseded";
            pendingManual.ProcessedAt = DateTime.UtcNow;
            pendingManual.Note = (pendingManual.Note ?? "") + " [Ersetzt durch Mollie-Zahlungsfluss]";
        }

        // Claim this subscription before calling Mollie at all — everything above this point
        // only *reads* `sub`, so two near-simultaneous requests (double-click, two browser tabs)
        // could otherwise both pass those checks before either writes, and both go on to create
        // a real, separate Mollie "first payment" charge. `MandateFlowClaim.SubscriptionId` is
        // the primary key, so whichever request inserts this row first wins; the second gets a
        // primary-key violation instead of also calling Mollie.
        var claimRow = new MandateFlowClaim { SubscriptionId = sub.Id };
        _db.MandateFlowClaims.Add(claimRow);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return new MollieFlowResult(false, "Es läuft bereits ein Zahlungsvorgang für dieses Abonnement. Bitte schließe diesen zuerst ab oder warte kurz.", null);
        }

        var limits = PlanLimits.Get(planEnum);

        // A SuperAdmin-set individual price for Starter/Professional (e.g. 0 € for friends &
        // family) only applies to that exact plan. If the tenant now books a different standard
        // plan themselves — or the individual price is free, which Mollie can't charge — they
        // pay the regular list price. Saved together with the ContractAcceptance below.
        if (planEnum != SubscriptionPlan.Agency)
        {
            var individualPrice = intervalEnum == SubscriptionInterval.Yearly ? sub.NegotiatedAnnualPrice : sub.NegotiatedMonthlyPrice;
            if (planEnum != sub.Plan || individualPrice is <= 0)
            {
                sub.NegotiatedMonthlyPrice = null;
                sub.NegotiatedAnnualPrice = null;
            }
        }

        try
        {
            // Immutable evidence of exactly what was accepted and under what commercial terms —
            // written before the Mollie call, not after, so it reflects the actual snapshot the
            // tenant agreed to even if the Mollie call itself then fails.
            _db.ContractAcceptances.Add(new ContractAcceptance
            {
                TenantId = tenantId,
                SubscriptionId = sub.Id,
                ActorUserId = actorUserId,
                TermsDocumentId = termsDoc.Id,
                PrivacyDocumentId = privacyDoc.Id,
                DpaDocumentId = dpaDoc.Id,
                Plan = planEnum.ToString(),
                Interval = intervalEnum.ToString(),
                PriceSnapshot = intervalEnum.PriceFor(sub, limits),
                CurrencySnapshot = "EUR",
                BusinessConfirmed = businessConfirmed,
            });
            await _db.SaveChangesAsync();

            var email = tenant.Settings.Email ?? "";
            if (string.IsNullOrEmpty(sub.MollieCustomerId))
            {
                var customer = await _mollie.CreateCustomerAsync(
                    tenant.Settings.LegalCompanyName ?? tenant.Name, email, "de_DE");
                sub.MollieCustomerId = customer.Id;
            }

            var redirectUrl = $"{_options.Value.RedirectUrlBase.TrimEnd('/')}/admin/subscription?mollieReturn=1";
            var payment = await _mollie.CreateFirstPaymentAsync(
                sub.MollieCustomerId!,
                intervalEnum.PriceFor(sub, limits),
                "EUR",
                $"GentleBook {limits.DisplayName}-Plan – Einrichtung SEPA-Mandat",
                redirectUrl,
                _options.Value.WebhookUrl,
                new Dictionary<string, string> { ["tenantId"] = tenantId.ToString(), ["plan"] = planEnum.ToString(), ["interval"] = intervalEnum.ToString() });

            sub.LastMolliePaymentId = payment.Id;
            sub.UpdatedAt = DateTime.UtcNow;
            _db.MandateFlowClaims.Remove(claimRow);
            await _db.SaveChangesAsync();

            return new MollieFlowResult(true, null, payment.CheckoutUrl());
        }
        catch (Exception ex)
        {
            // Release the claim so a transient Mollie failure doesn't permanently lock the
            // tenant out of ever starting the mandate flow again.
            try
            {
                _db.MandateFlowClaims.Remove(claimRow);
                await _db.SaveChangesAsync();
            }
            catch { /* best effort — a stuck claim row just needs manual cleanup later */ }

            // A rejection *from Mollie itself* (e.g. an invalid webhook URL, a declined
            // customer) is an expected, user-facing outcome, not a server bug — surface
            // Mollie's own detail instead of a generic 500. Anything else (DB down, bug in
            // our own code) is unexpected and should still bubble up as a 500.
            if (ex is MollieApiException mollieEx)
                return new MollieFlowResult(false, mollieEx.MollieDetail ?? "Die Zahlungsanfrage bei Mollie ist fehlgeschlagen.", null);
            throw;
        }
    }

    /// <summary>
    /// Called only by the webhook after it has independently re-fetched and confirmed the
    /// payment's real status from Mollie — never from unverified webhook payload data.
    /// </summary>
    public async Task ProcessPaymentEventAsync(MolliePayment payment)
    {
        // First-payment (mandate setup) path: matched by the payment id we stored ourselves.
        var sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.LastMolliePaymentId == payment.Id);
        if (sub != null)
        {
            await HandleFirstPaymentResultAsync(sub, payment);
            return;
        }

        // Recurring-cycle path: matched by the Mollie subscription id already on file.
        if (!string.IsNullOrEmpty(payment.SubscriptionId))
        {
            sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.MollieSubscriptionId == payment.SubscriptionId);
            if (sub != null)
            {
                await HandleRecurringPaymentResultAsync(sub, payment);
                return;
            }
        }

        _logger.LogWarning("Mollie webhook: payment {PaymentId} did not match any known Subscription.", payment.Id);
        await _audit.LogAsync("mollie.webhook_unmatched_payment", "MolliePayment", payment.Id);
    }

    // Does NOT unilaterally finalize Status → Cancelled anymore. A tenant-initiated cancel
    // (CancelSubscriptionAsync below) or the dunning auto-cancel job calls Mollie's DELETE
    // themselves and Mollie echoes it back here as a webhook — finalizing on that echo would
    // deactivate the tenant immediately, violating "access continues until period end."
    // Real finalization is owned by SubscriptionService.ProcessPendingCancellationsAsync
    // (period-end) and SubscriptionService.ProcessDunningAsync (grace-period expiry).
    public async Task ProcessSubscriptionEventAsync(MollieSubscription subscription)
    {
        var sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.MollieSubscriptionId == subscription.Id);
        if (sub == null)
        {
            _logger.LogWarning("Mollie webhook: subscription {SubscriptionId} did not match any known Subscription.", subscription.Id);
            return;
        }

        if (subscription.Status is "canceled" or "suspended" or "completed")
        {
            if (sub.Status == SubscriptionStatus.Cancelled)
            {
                // Our own DELETE call (cancel endpoint or dunning job) echoed back — audit only.
                await _audit.LogAsync("mollie.subscription_cancel_confirmed", "Subscription", sub.Id.ToString(), subscription.Status, sub.TenantId);
                return;
            }

            if (sub.CancelRequestedAt != null)
            {
                // Tenant-initiated cancellation already recorded; ProcessPendingCancellationsAsync
                // finalizes Status at period end, not this webhook.
                await _audit.LogAsync("mollie.subscription_cancel_confirmed_pending_period_end", "Subscription", sub.Id.ToString(), subscription.Status, sub.TenantId);
                return;
            }

            // Genuinely unprompted external cancellation (Mollie dashboard, invalidated mandate).
            // Treat like a tenant self-cancel so access still runs out gracefully at period end
            // instead of an abrupt cutoff, but flag it for ops via a warning log.
            sub.CancelRequestedAt = DateTime.UtcNow;
            sub.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            _logger.LogWarning("Mollie subscription {MollieSubscriptionId} was cancelled externally for Subscription {SubscriptionId}", subscription.Id, sub.Id);
            await _audit.LogAsync("mollie.subscription_cancelled_externally", "Subscription", sub.Id.ToString(), subscription.Status, sub.TenantId);
        }
    }

    private async Task HandleFirstPaymentResultAsync(Subscription sub, MolliePayment payment)
    {
        if (payment.IsPaid)
        {
            if (string.IsNullOrEmpty(sub.MollieSubscriptionId) && !string.IsNullOrEmpty(payment.MandateId))
            {
                // Same double-Mollie-subscription race StartMandateFlowAsync's claim row guards
                // against, but on the *processing* side: this method is reachable from two
                // independent pathways on the same payment — a real-time webhook delivery
                // (MollieWebhookController) and the hourly MollieReconciliationJob, which calls
                // ProcessPaymentEventAsync directly and never goes through the webhook's own
                // (id, status) dedup table. Two overlapping calls would both read
                // MollieSubscriptionId as still-null and both call Mollie's CreateSubscriptionAsync,
                // creating two live recurring subscriptions for the same tenant — reuse
                // MandateFlowClaim (its SubscriptionId PK) as a DB-level lock here too.
                var claimRow = new MandateFlowClaim { SubscriptionId = sub.Id };
                _db.MandateFlowClaims.Add(claimRow);
                try
                {
                    await _db.SaveChangesAsync();
                }
                catch (DbUpdateException)
                {
                    // Another concurrent call (webhook vs. reconciliation, or two overlapping
                    // reconciliation runs) is already creating the subscription for this payment —
                    // step aside. Whichever one wins persists MollieSubscriptionId, so the next
                    // delivery/run of this same payment will see it set and skip this branch.
                    _logger.LogInformation("Mollie first-payment processing for Subscription {SubscriptionId} already in flight elsewhere — skipping.", sub.Id);
                    return;
                }

                try
                {
                    var targetPlan = ParsePlanFromMetadata(payment);
                    var limits = PlanLimits.Get(targetPlan);
                    var intervalEnum = ParseIntervalFromMetadata(payment);
                    var mollieSub = await _mollie.CreateSubscriptionAsync(
                        sub.MollieCustomerId!, payment.MandateId!, intervalEnum.PriceFor(sub, limits), "EUR", intervalEnum.ToMollieInterval(),
                        intervalEnum.AddInterval(DateTime.UtcNow), $"GentleBook {limits.DisplayName}-Abonnement", _options.Value.WebhookUrl,
                        new Dictionary<string, string> { ["tenantId"] = sub.TenantId.ToString() });

                    sub.Plan = targetPlan;
                    sub.Interval = intervalEnum;
                    sub.MollieMandateId = payment.MandateId;
                    sub.MollieSubscriptionId = mollieSub.Id;
                    sub.MollieMandateSignedAt = DateTime.UtcNow;
                    sub.Status = SubscriptionStatus.Active;
                    sub.RetentionEndsAt = null;
                    sub.RetentionWarningEmailSent = false;
                    sub.OperationalDataDeletedAt = null;
                    var periodStart = DateTime.UtcNow;
                    var periodEnd = sub.Interval.AddInterval(periodStart);
                    sub.CurrentPeriodStart = periodStart;
                    sub.CurrentPeriodEnd = periodEnd;
                    sub.UpdatedAt = DateTime.UtcNow;
                    var acceptedRequest = await _db.SubscriptionRequests.FirstOrDefaultAsync(r =>
                        r.TenantId == sub.TenantId && r.RequestedPlan == sub.Plan.ToString() && r.Status == "Accepted");
                    if (acceptedRequest != null)
                    {
                        acceptedRequest.Status = "Activated";
                        acceptedRequest.ProcessedAt = DateTime.UtcNow;
                    }
                    // Fetch+mutate rather than ExecuteUpdateAsync: a single-row update by PK has no
                    // performance reason to bypass change tracking here, and ExecuteUpdateAsync
                    // isn't supported against EF Core's InMemory provider (test-only), which left
                    // this entire activation path untestable.
                    var tenantToActivate = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == sub.TenantId);
                    if (tenantToActivate != null)
                    {
                        tenantToActivate.IsActive = true;
                        tenantToActivate.UpdatedAt = DateTime.UtcNow;
                    }
                    _db.MandateFlowClaims.Remove(claimRow);
                    await _db.SaveChangesAsync();

                    await _audit.LogAsync("mollie.subscription_activated", "Subscription", sub.Id.ToString(), sub.Plan.ToString(), sub.TenantId);
                    await SendActivationEmailAsync(sub, limits);
                    EnqueueInvoice(sub.Id, payment.Id, limits.DisplayName, payment.Amount?.AsDecimal ?? intervalEnum.PriceFor(sub, limits), periodStart, periodEnd);
                }
                catch
                {
                    // Release the claim so a transient Mollie failure doesn't permanently lock
                    // this subscription out of ever being activated by a later retry (webhook
                    // redelivery or the next reconciliation run).
                    try
                    {
                        _db.MandateFlowClaims.Remove(claimRow);
                        await _db.SaveChangesAsync();
                    }
                    catch { /* best effort — a stuck claim row just needs manual cleanup later */ }
                    throw;
                }
            }
        }
        else if (payment.IsFailedOrExpired)
        {
            await _audit.LogAsync("mollie.first_payment_failed", "Subscription", sub.Id.ToString(), payment.Status, sub.TenantId);
        }
    }

    private async Task HandleRecurringPaymentResultAsync(Subscription sub, MolliePayment payment)
    {
        // A chargeback/refund can arrive weeks after the payment was originally marked "paid" —
        // Mollie sends a fresh webhook call for the same payment id when it happens. Flag the
        // subscription for review via the existing dunning/PastDue flow rather than silently
        // leaving it Active despite the reclaimed funds.
        if (payment.HasChargeback || payment.HasRefund)
        {
            sub.Status = SubscriptionStatus.PastDue;
            if (sub.PastDueSince == null)
                sub.PastDueSince = DateTime.UtcNow;
            sub.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            var kind = payment.HasChargeback ? "chargeback" : "refund";
            _logger.LogWarning("Mollie payment {PaymentId} for Subscription {SubscriptionId} has a {Kind} — flagged PastDue for review.", payment.Id, sub.Id, kind);
            await _audit.LogAsync($"mollie.payment_{kind}", "Subscription", sub.Id.ToString(), payment.Id, sub.TenantId);
            return;
        }

        if (payment.IsPaid)
        {
            var limits = PlanLimits.Get(sub.Plan);
            var periodStart = DateTime.UtcNow;
            var periodEnd = sub.Interval.AddInterval(periodStart);

            sub.Status = SubscriptionStatus.Active;
            sub.RetentionEndsAt = null;
            sub.RetentionWarningEmailSent = false;
            sub.OperationalDataDeletedAt = null;
            sub.CurrentPeriodStart = periodStart;
            sub.CurrentPeriodEnd = periodEnd;
            // Clears any in-progress dunning episode — a recovered payment cancels the grace-period clock.
            sub.PastDueSince = null;
            sub.FailedPaymentCount = 0;
            sub.LastFailedMolliePaymentId = null;
            sub.DunningWarningEmailSent = false;
            sub.UpdatedAt = DateTime.UtcNow;
            await _db.Tenants.Where(t => t.Id == sub.TenantId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(t => t.IsActive, true)
                    .SetProperty(t => t.UpdatedAt, DateTime.UtcNow));
            await _db.SaveChangesAsync();

            await _audit.LogAsync("mollie.recurring_payment_paid", "Subscription", sub.Id.ToString(), payment.Id, sub.TenantId);
            EnqueueInvoice(sub.Id, payment.Id, limits.DisplayName, payment.Amount?.AsDecimal ?? sub.Interval.PriceFor(sub, limits), periodStart, periodEnd);
        }
        else if (payment.IsFailedOrExpired)
        {
            // Mollie retries failed SEPA collections itself — reflect the risk, don't cancel yet.
            // SubscriptionService.ProcessDunningAsync auto-cancels after a grace period.
            sub.Status = SubscriptionStatus.PastDue;
            if (sub.PastDueSince == null)
                sub.PastDueSince = DateTime.UtcNow;

            // Dedup against MollieReconciliationJob's hourly replay of the same still-failing
            // payment — only count a genuinely new failed payment id.
            if (payment.Id != sub.LastFailedMolliePaymentId)
            {
                sub.FailedPaymentCount++;
                sub.LastFailedMolliePaymentId = payment.Id;
            }
            sub.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await _audit.LogAsync("mollie.recurring_payment_failed", "Subscription", sub.Id.ToString(), payment.Id, sub.TenantId);
        }
    }

    public record CancelResult(bool Success, string? Error, DateTime? CancelRequestedAt, DateTime? CurrentPeriodEnd, string Message);

    /// <summary>
    /// Tenant-initiated cancellation. Cancels the Mollie subscription (not the mandate)
    /// immediately so no further charge is even attempted, while access stays available
    /// until CurrentPeriodEnd — finalized later by ProcessPendingCancellationsAsync.
    /// </summary>
    public async Task<CancelResult> CancelSubscriptionAsync(Guid tenantId, string? reason)
    {
        var sub = await _db.Subscriptions.Include(s => s.Tenant).ThenInclude(t => t.Settings)
            .FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (sub == null)
            return new CancelResult(false, "Kein Abonnement gefunden.", null, null, "");

        if (sub.Status == SubscriptionStatus.Cancelled)
            return new CancelResult(true, null, sub.CancelRequestedAt, sub.CurrentPeriodEnd, "Das Abonnement ist bereits gekündigt.");

        if (sub.CancelRequestedAt != null)
            return new CancelResult(true, null, sub.CancelRequestedAt, sub.CurrentPeriodEnd, "Die Kündigung wurde bereits entgegengenommen.");

        var reasonTrimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        // Trial has no paid period to run out — cancel finalizes immediately.
        if (sub.Status == SubscriptionStatus.Trial)
        {
            sub.Status = SubscriptionStatus.Cancelled;
            sub.CancelledAt = DateTime.UtcNow;
            sub.RetentionEndsAt = sub.CancelledAt.Value.AddDays(30);
            sub.RetentionWarningEmailSent = false;
            sub.Tenant.IsActive = false;
            sub.CancelReason = reasonTrimmed;
            sub.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await _audit.LogAsync("subscription.cancel_requested", "Subscription", sub.Id.ToString(), "Trial", sub.TenantId);
            return new CancelResult(true, null, sub.CancelledAt, null, "Testphase beendet.");
        }

        var now = DateTime.UtcNow;

        if (!string.IsNullOrEmpty(sub.MollieSubscriptionId))
        {
            try
            {
                await _mollie.CancelSubscriptionAsync(sub.MollieCustomerId!, sub.MollieSubscriptionId!);
            }
            catch (Exception ex)
            {
                // Never let a Mollie outage silently drop the tenant's cancellation intent —
                // record it locally now, retry the Mollie-side DELETE via Hangfire.
                _logger.LogError(ex, "Cancel: Mollie DELETE failed for Subscription {SubscriptionId}, queuing retry.", sub.Id);
                sub.CancelRequestedAt = now;
                sub.CancelReason = reasonTrimmed;
                sub.UpdatedAt = now;
                await _db.SaveChangesAsync();
                _backgroundJobClient.Enqueue<MollieService>(s => s.RetryCancelMollieSubscriptionAsync(sub.Id, CancellationToken.None));
                await _audit.LogAsync("subscription.cancel_mollie_call_failed_queued_retry", "Subscription", sub.Id.ToString(), ex.Message, sub.TenantId);
                await SendCancelConfirmationEmailAsync(sub);
                return new CancelResult(true, null, sub.CancelRequestedAt, sub.CurrentPeriodEnd,
                    "Kündigung bestätigt. Ihr Zugang bleibt bis zum Ende der bezahlten Periode bestehen.");
            }
        }
        // else: no Mollie subscription on file (e.g. manually activated tenant) — nothing to
        // cancel at Mollie, the period-end job finalizes exactly the same way.

        sub.CancelRequestedAt = now;
        sub.CancelReason = reasonTrimmed;
        sub.UpdatedAt = now;
        await _db.SaveChangesAsync();

        await _audit.LogAsync("subscription.cancel_requested", "Subscription", sub.Id.ToString(), reasonTrimmed ?? "", sub.TenantId);
        await SendCancelConfirmationEmailAsync(sub);

        return new CancelResult(true, null, sub.CancelRequestedAt, sub.CurrentPeriodEnd,
            "Kündigung bestätigt. Ihr Zugang bleibt bis zum Ende der bezahlten Periode bestehen.");
    }

    public record ChangePlanResult(
        bool Success, string? Error, string? Plan, string? Interval,
        int? CurrentEmployees = null, int? EmployeeLimit = null,
        int? CurrentServices = null, int? ServiceLimit = null);

    /// <summary>
    /// Self-service plan/interval change for a tenant that already has an active Mollie
    /// subscription — StartMandateFlowAsync explicitly refuses this case, and cancel-then-
    /// resubscribe doesn't work either (Status stays Active until period end). Uses Mollie's
    /// subscription PATCH to change amount/interval in place: no new mandate, no checkout
    /// redirect. No proration — the new price takes effect at the next Mollie-triggered charge;
    /// upgrades get the higher limits immediately, downgrades are rejected if current usage
    /// wouldn't fit (never auto-deletes employees/services — the admin reduces usage first).
    /// </summary>
    public async Task<ChangePlanResult> ChangePlanAsync(Guid tenantId, string plan, string? interval)
    {
        if (!Enum.TryParse<SubscriptionPlan>(plan, ignoreCase: true, out var newPlan) || newPlan == SubscriptionPlan.Trial)
            return new ChangePlanResult(false, "Ungültiger Plan.", null, null);

        // Agency has no fixed price ("Preis auf Anfrage") — a self-service upgrade would charge
        // the global PlanLimits fallback instead of an individually negotiated amount. SuperAdmin
        // sets Agency up manually (with a negotiated price) after a contact-form request instead.
        if (newPlan == SubscriptionPlan.Agency)
            return new ChangePlanResult(false, "Der Agency-Plan wird individuell angeboten. Bitte fordern Sie ein Angebot an.", null, null);

        var newInterval = Enum.TryParse<SubscriptionInterval>(interval, ignoreCase: true, out var parsedInterval)
            ? parsedInterval
            : SubscriptionInterval.Monthly;

        var sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (sub == null)
            return new ChangePlanResult(false, "Kein Abonnement gefunden.", null, null);

        if (sub.Status != SubscriptionStatus.Active || string.IsNullOrEmpty(sub.MollieSubscriptionId))
            return new ChangePlanResult(false, "Kein aktives Mollie-Abonnement. Bitte zuerst abonnieren.", null, null);

        if (sub.Plan == newPlan && sub.Interval == newInterval)
            return new ChangePlanResult(true, null, sub.Plan.ToString(), sub.Interval.ToString());

        var newLimits = PlanLimits.Get(newPlan);
        var employeeCount = await _db.Employees.CountAsync(e => e.TenantId == tenantId && e.IsActive);
        var serviceCount = await _db.Services.CountAsync(s => s.TenantId == tenantId && s.IsActive);

        if (!PlanLimits.IsUnlimited(newLimits.MaxEmployees) && employeeCount > newLimits.MaxEmployees)
            return new ChangePlanResult(false,
                $"Ihr aktueller Bestand hat {employeeCount} aktive Mitarbeiter, der {newLimits.DisplayName}-Plan erlaubt maximal {newLimits.MaxEmployees}. Bitte deaktivieren Sie zuerst {employeeCount - newLimits.MaxEmployees} Mitarbeiter und versuchen Sie es erneut.",
                null, null, employeeCount, newLimits.MaxEmployees);

        if (!PlanLimits.IsUnlimited(newLimits.MaxServices) && serviceCount > newLimits.MaxServices)
            return new ChangePlanResult(false,
                $"Sie haben {serviceCount} aktive Services, der {newLimits.DisplayName}-Plan erlaubt maximal {newLimits.MaxServices}. Bitte deaktivieren Sie zuerst {serviceCount - newLimits.MaxServices} Services und versuchen Sie es erneut.",
                null, null, null, null, serviceCount, newLimits.MaxServices);

        // The currently selected booking-page template can be tier-locked (LinkPageTemplates)
        // — that's only enforced when SAVING a new template choice, never at render time, so a
        // downgrade would otherwise leave a higher-tier template silently live on the public
        // booking page forever. Block until the admin picks a compatible template first.
        var linktreeConfig = await _db.TenantSettings
            .Where(s => s.TenantId == tenantId)
            .Select(s => s.LinktreeConfig)
            .FirstOrDefaultAsync();

        if (!string.IsNullOrWhiteSpace(linktreeConfig))
        {
            string? currentTemplate = null;
            try
            {
                using var parsed = JsonDocument.Parse(linktreeConfig);
                if (parsed.RootElement.TryGetProperty("pageTemplate", out var templateProp) && templateProp.ValueKind == JsonValueKind.String)
                    currentTemplate = templateProp.GetString();
            }
            catch (JsonException) { /* malformed config — nothing to validate, same as the save-time check */ }

            if (currentTemplate != null)
            {
                var requiredPlanName = LinkPageTemplates.ValidateTemplateForPlan(currentTemplate, newPlan);
                if (requiredPlanName != null)
                    return new ChangePlanResult(false,
                        $"Ihre aktuell gewählte Buchungsseiten-Vorlage erfordert mindestens den {requiredPlanName}-Plan. Bitte wählen Sie unter \"Meine Links\" zuerst eine andere Vorlage und versuchen Sie den Wechsel danach erneut.",
                        null, null);
            }
        }

        // An individual price (Agency offer or a SuperAdmin discount) belongs to the plan it was
        // set for — a self-service switch to another standard plan pays that plan's list price.
        if (newPlan != sub.Plan)
        {
            sub.NegotiatedMonthlyPrice = null;
            sub.NegotiatedAnnualPrice = null;
        }

        if (!await TryUpdateMollieSubscriptionAsync(sub, newLimits, newInterval))
            return new ChangePlanResult(false, "Preisänderung bei Mollie fehlgeschlagen. Bitte versuchen Sie es später erneut oder kontaktieren Sie den Support.", null, null);

        var oldPlan = sub.Plan;
        var oldInterval = sub.Interval;
        sub.Plan = newPlan;
        sub.Interval = newInterval;
        sub.UpdatedAt = DateTime.UtcNow;

        // A tenant who actively picks a (new, paid) plan clearly wants to keep their account —
        // otherwise they'd be billed under the new plan yet still scheduled for cancellation at
        // period end by ProcessPendingCancellationsAsync, which only looks at CancelRequestedAt.
        // Same reasoning as ApplyAcceptedAgencyOfferAsync below.
        var hadPendingCancellation = sub.CancelRequestedAt != null;
        sub.CancelRequestedAt = null;
        sub.CancelledAt = null;
        sub.CancelReason = null;

        await _db.SaveChangesAsync();

        await _audit.LogAsync("subscription.plan_changed_self_service", "Subscription", sub.Id.ToString(),
            $"{oldPlan} ({oldInterval}) → {newPlan} ({newInterval})" + (hadPendingCancellation ? " [cleared pending cancellation]" : ""), tenantId);

        return new ChangePlanResult(true, null, sub.Plan.ToString(), sub.Interval.ToString());
    }

    /// <summary>
    /// Best-effort Mollie sync for SuperAdmin's manual ChangePlan override — pushes whatever
    /// Plan/Interval is already saved on the subscription to Mollie. No fit-check (an admin
    /// override is allowed to exceed limits deliberately, e.g. a support case); failures are
    /// logged, never thrown, so the DB-level override always succeeds regardless of Mollie.
    /// </summary>
    public async Task<ChangePlanResult> ApplyAcceptedAgencyOfferAsync(Guid tenantId, SubscriptionInterval interval)
    {
        var sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (sub == null || sub.Status != SubscriptionStatus.Active || string.IsNullOrEmpty(sub.MollieSubscriptionId))
            return new ChangePlanResult(false, "Kein aktives Mollie-Abonnement gefunden.", null, null);

        var price = interval == SubscriptionInterval.Yearly ? sub.NegotiatedAnnualPrice : sub.NegotiatedMonthlyPrice;
        if (price == null || price <= 0)
            return new ChangePlanResult(false, "Für das gewählte Intervall ist kein Agency-Angebot hinterlegt.", null, null);

        if (!await TryUpdateMollieSubscriptionAsync(sub, PlanLimits.Get(SubscriptionPlan.Agency), interval))
            return new ChangePlanResult(false, "Die Preisänderung konnte bei Mollie nicht gespeichert werden.", null, null);

        var oldPlan = sub.Plan;
        var oldInterval = sub.Interval;
        sub.Plan = SubscriptionPlan.Agency;
        sub.Interval = interval;
        sub.UpdatedAt = DateTime.UtcNow;

        // Accepting a new paid offer implies the tenant wants to continue — otherwise they'd be
        // billed the new Agency price yet still scheduled for cancellation at period end by
        // ProcessPendingCancellationsAsync, which only looks at CancelRequestedAt.
        var hadPendingCancellation = sub.CancelRequestedAt != null;
        sub.CancelRequestedAt = null;
        sub.CancelledAt = null;
        sub.CancelReason = null;

        await _db.SaveChangesAsync();
        await _audit.LogAsync("subscription.agency_offer_applied", "Subscription", sub.Id.ToString(),
            $"{oldPlan} ({oldInterval}) → Agency ({interval}), {price:0.00} EUR" + (hadPendingCancellation ? " [cleared pending cancellation]" : ""), tenantId);
        await SendActivationEmailAsync(sub, PlanLimits.Get(SubscriptionPlan.Agency));

        return new ChangePlanResult(true, null, sub.Plan.ToString(), sub.Interval.ToString());
    }

    public record MollieRecentPayment(string Id, string Status, decimal Amount, string Currency, string? Description, DateTime CreatedAt);

    public record MollieLiveBillingStatus(
        bool Available,
        string? Error,
        string? SubscriptionStatus,
        DateTime? NextPaymentDate,
        string? MandateStatus,
        string? ConsumerName,
        string? ConsumerAccountMasked,
        List<MollieRecentPayment> RecentPayments);

    /// <summary>
    /// On-demand live read from Mollie for the SuperAdmin billing overview — deliberately not
    /// cached/stored locally, so the admin always sees Mollie's own current truth (mandate
    /// status, next charge date) instead of whatever GentleBook's DB last had from a webhook or
    /// reconciliation run. Never throws — a Mollie outage degrades to "live check unavailable",
    /// not a broken page; the caller still has the locally stored Subscription fields to fall
    /// back on.
    /// </summary>
    public async Task<MollieLiveBillingStatus> GetLiveBillingStatusAsync(Guid tenantId)
    {
        var sub = await _db.Subscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (sub == null || string.IsNullOrEmpty(sub.MollieCustomerId))
            return new MollieLiveBillingStatus(false, "Kein Mollie-Kunde für diesen Tenant.", null, null, null, null, null, new());

        try
        {
            string? subscriptionStatus = null;
            DateTime? nextPaymentDate = null;
            if (!string.IsNullOrEmpty(sub.MollieSubscriptionId))
            {
                var mollieSub = await _mollie.GetSubscriptionAsync(sub.MollieCustomerId, sub.MollieSubscriptionId);
                subscriptionStatus = mollieSub.Status;
                nextPaymentDate = mollieSub.NextPaymentDate;
            }

            string? mandateStatus = null;
            string? consumerName = null;
            string? consumerAccountMasked = null;
            if (!string.IsNullOrEmpty(sub.MollieMandateId))
            {
                var mandate = await _mollie.GetMandateAsync(sub.MollieCustomerId, sub.MollieMandateId);
                mandateStatus = mandate?.Status;
                consumerName = mandate?.Details?.ConsumerName;
                consumerAccountMasked = MaskIban(mandate?.Details?.ConsumerAccount);
            }

            var payments = await _mollie.GetCustomerPaymentsAsync(sub.MollieCustomerId);
            var recentPayments = payments
                .OrderByDescending(p => p.CreatedAt)
                .Take(20)
                .Select(p => new MollieRecentPayment(p.Id, p.Status, p.Amount?.AsDecimal ?? 0m, p.Amount?.Currency ?? "EUR", p.Description, p.CreatedAt))
                .ToList();

            return new MollieLiveBillingStatus(true, null, subscriptionStatus, nextPaymentDate, mandateStatus, consumerName, consumerAccountMasked, recentPayments);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live Mollie billing status fetch failed for Subscription {SubscriptionId}", sub.Id);
            return new MollieLiveBillingStatus(false, "Live-Abfrage bei Mollie ist gerade fehlgeschlagen.", null, null, null, null, null, new());
        }
    }

    private static string? MaskIban(string? iban) =>
        string.IsNullOrEmpty(iban) || iban.Length < 8 ? iban : $"{iban[..4]} •••• •••• •••• {iban[^4..]}";

    public async Task<bool> TrySyncPlanToMollieAsync(Guid tenantId)
    {
        var sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        if (sub == null || string.IsNullOrEmpty(sub.MollieSubscriptionId))
            return false;

        // A SuperAdmin may set a free (0 €) price, e.g. for friends & family. Mollie can't
        // bill 0 €, so never PATCH/recreate with that amount — the existing Mollie subscription
        // has to be cancelled manually instead, otherwise it keeps charging the old amount.
        var limits = PlanLimits.Get(sub.Plan);
        if (sub.Interval.PriceFor(sub, limits) <= 0)
        {
            _logger.LogWarning("Subscription {SubscriptionId} was set to 0 € but still has Mollie subscription {MollieSubscriptionId} — cancel it manually.", sub.Id, sub.MollieSubscriptionId);
            return false;
        }

        return await TryUpdateMollieSubscriptionAsync(sub, limits, sub.Interval);
    }

    private async Task<bool> TryUpdateMollieSubscriptionAsync(Subscription sub, PlanLimits.Limits limits, SubscriptionInterval interval)
    {
        try
        {
            await _mollie.UpdateSubscriptionAsync(
                sub.MollieCustomerId!, sub.MollieSubscriptionId!, interval.PriceFor(sub, limits), "EUR", interval.ToMollieInterval(),
                $"GentleBook {limits.DisplayName}-Abonnement");
            return true;
        }
        catch (MollieApiException ex) when (ex.StatusCode is 404 or 410 or 422)
        {
            // The Mollie subscription resource is already gone — CancelSubscriptionAsync deletes
            // it at Mollie immediately even though local access (and this Subscription row) stays
            // Active until period end, so a tenant who cancelled and then changes plan/accepts a
            // new offer within their remaining paid period hits exactly this. Confirmed live:
            // Mollie answers PATCH on a cancelled subscription with 422 "The subscription has
            // been cancelled" (not 404/410 as the DELETE-then-GET pattern elsewhere in this file
            // would suggest). The SEPA mandate itself is untouched by a subscription cancellation,
            // so recreate the subscription against the existing mandate instead of failing
            // outright — no new mandate/checkout needed. The first charge is scheduled at the
            // tenant's existing paid-through date (never earlier) so this never causes a surprise
            // immediate charge.
            if (string.IsNullOrEmpty(sub.MollieMandateId))
            {
                _logger.LogError("Mollie subscription {SubscriptionId} is gone and no mandate is on file to recreate it.", sub.Id);
                return false;
            }
            try
            {
                var startDate = sub.CurrentPeriodEnd is { } periodEnd && periodEnd > DateTime.UtcNow
                    ? periodEnd
                    : interval.AddInterval(DateTime.UtcNow);
                var recreated = await _mollie.CreateSubscriptionAsync(
                    sub.MollieCustomerId!, sub.MollieMandateId, interval.PriceFor(sub, limits), "EUR", interval.ToMollieInterval(),
                    startDate, $"GentleBook {limits.DisplayName}-Abonnement", _options.Value.WebhookUrl,
                    new Dictionary<string, string> { ["tenantId"] = sub.TenantId.ToString() });
                sub.MollieSubscriptionId = recreated.Id;
                _logger.LogInformation("Recreated Mollie subscription {NewSubscriptionId} for Subscription {SubscriptionId} after the previous one was gone.", recreated.Id, sub.Id);
                return true;
            }
            catch (Exception ex2)
            {
                _logger.LogError(ex2, "Mollie subscription recreate failed for Subscription {SubscriptionId}", sub.Id);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Mollie subscription PATCH failed for Subscription {SubscriptionId}", sub.Id);
            return false;
        }
    }

    [AutomaticRetry(Attempts = 5, DelaysInSeconds = new[] { 60, 300, 900, 3600, 3600 })]
    public async Task RetryCancelMollieSubscriptionAsync(Guid subscriptionId, CancellationToken ct)
    {
        var sub = await _db.Subscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (sub?.MollieSubscriptionId == null || sub.MollieCustomerId == null) return;

        try
        {
            await _mollie.CancelSubscriptionAsync(sub.MollieCustomerId, sub.MollieSubscriptionId, ct);
        }
        catch (MollieApiException ex) when (ex.StatusCode is 404 or 410)
        {
            // Already cancelled/gone on Mollie's side — treat as success.
        }
        await _audit.LogAsync("subscription.cancel_mollie_retry_succeeded", "Subscription", sub.Id.ToString(), "", sub.TenantId);
    }

    private async Task SendActivationEmailAsync(Subscription sub, PlanLimits.Limits limits)
    {
        try
        {
            var admin = await _db.PlatformUsers
                .Where(u => u.TenantId == sub.TenantId && u.Role == PlatformRole.TenantAdmin)
                .OrderBy(u => u.CreatedAt)
                .FirstOrDefaultAsync();
            if (admin == null) return;
            await _emailService.SendPlanActivatedEmailAsync(
                admin.Email, admin.FirstName, limits.DisplayName, sub.Interval.PriceFor(sub, limits), sub.Interval, sub.CurrentPeriodEnd);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send activation email for Subscription {SubscriptionId}", sub.Id);
        }
    }

    private async Task SendCancelConfirmationEmailAsync(Subscription sub)
    {
        try
        {
            var admin = await _db.PlatformUsers
                .Where(u => u.TenantId == sub.TenantId && u.Role == PlatformRole.TenantAdmin)
                .OrderBy(u => u.CreatedAt)
                .FirstOrDefaultAsync();
            if (admin == null) return;

            var limits = PlanLimits.Get(sub.Plan);
            await _emailService.SendSubscriptionCancelledConfirmationAsync(
                admin.Email, admin.FirstName, limits.DisplayName, sub.CurrentPeriodEnd);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send cancellation confirmation email for Subscription {SubscriptionId}", sub.Id);
        }
    }

    // Only German ("de") legal text is operative — the B2B-AGB/Datenschutz/AVV are drafted for
    // German business customers (see LEGAL_AUDIT_2026-09-06.md); an English translation, if one
    // is ever added, doesn't change which version was actually agreed to.
    private async Task<LegalDocument?> GetLatestLegalDocumentAsync(LegalDocumentType type) =>
        await _db.LegalDocuments
            .Where(d => d.Type == type && d.Language == "de")
            .OrderByDescending(d => d.ReleasedAt)
            .FirstOrDefaultAsync();

    private static SubscriptionPlan ParsePlanFromMetadata(MolliePayment payment) =>
        payment.Metadata != null && payment.Metadata.TryGetValue("plan", out var p) && Enum.TryParse<SubscriptionPlan>(p, out var parsed)
            ? parsed
            : SubscriptionPlan.Starter;

    private static SubscriptionInterval ParseIntervalFromMetadata(MolliePayment payment) =>
        payment.Metadata != null && payment.Metadata.TryGetValue("interval", out var i) && Enum.TryParse<SubscriptionInterval>(i, out var parsed)
            ? parsed
            : SubscriptionInterval.Monthly;

    // GentleBook generates and emails its own invoice — no Gentle.Suite CRM dependency.
    // CrmPushService remains in the codebase for a future CRM re-hook but is no longer called.
    // planName/amount/period are captured here, at the moment the payment was confirmed, and
    // carried into the (possibly much later) Hangfire job rather than re-derived from the
    // Subscription row when the job runs — see the comment on InvoiceService.GenerateAndSendInvoiceAsync.
    private void EnqueueInvoice(Guid subscriptionId, string molliePaymentId, string planName, decimal amount, DateTime periodStart, DateTime periodEnd) =>
        _backgroundJobClient.Enqueue<InvoiceService>(s => s.GenerateAndSendInvoiceAsync(subscriptionId, molliePaymentId, planName, amount, periodStart, periodEnd, CancellationToken.None));
}
