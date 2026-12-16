using GentleBook.Api.Services;
using GentleBook.Api.Services.AI;
using Hangfire;

namespace GentleBook.Api.Options
{
    // Add this class to your project
    public class HangfireJobScheduler : IHostedService
    {
        private readonly IRecurringJobManager _recurringJobManager;
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<HangfireJobScheduler> _logger;

        public HangfireJobScheduler(
            IRecurringJobManager recurringJobManager,
            IServiceProvider serviceProvider,
            ILogger<HangfireJobScheduler> logger)
        {
            _recurringJobManager = recurringJobManager;
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting Hangfire job scheduler");

            // Schedule daily reminders at 8:00 AM UTC
            _recurringJobManager.AddOrUpdate<ReminderService>(
                "daily-reminders",
                service => service.SendDailyRemindersAsync(),
                Cron.Daily(8, 0));

            // Daily 01:00 UTC — set expired trials to Status=Expired + send expiration email
            _recurringJobManager.AddOrUpdate<SubscriptionService>(
                "process-expired-trials",
                s => s.ProcessExpiredTrialsAsync(),
                Cron.Daily(1, 0));

            // Daily 09:00 UTC — send warning emails at 7 and 3 days before expiry
            _recurringJobManager.AddOrUpdate<SubscriptionService>(
                "trial-warning-emails",
                s => s.SendTrialWarningEmailsAsync(),
                Cron.Daily(9, 0));

            // Hourly — mark bookings whose end time + grace period has passed as NoShow
            _recurringJobManager.AddOrUpdate<NoShowService>(
                "auto-no-show",
                s => s.MarkNoShowsAsync(),
                Cron.Hourly());

            // Hourly — Agency only: mark bookings whose end time + grace period has passed as
            // Completed, then award loyalty points for each.
            _recurringJobManager.AddOrUpdate<BookingCompletionService>(
                "auto-complete-bookings",
                s => s.AutoCompleteBookingsAsync(),
                Cron.Hourly());

            // Every 2 hours — Agency only: send "how was your appointment" emails for bookings
            // completed since the last run.
            _recurringJobManager.AddOrUpdate<ReviewRequestService>(
                "send-review-requests",
                s => s.SendReviewRequestsAsync(),
                "0 */2 * * *");

            // Every 3 hours — Agency + allowed-industry only: remind customers with an unfilled
            // intake form ~24h after booking, while the appointment is still upcoming.
            _recurringJobManager.AddOrUpdate<IntakeFormReminderService>(
                "send-intake-form-reminders",
                s => s.SendRemindersAsync(),
                "0 */3 * * *");

            // Daily 02:30 UTC — NiSV: delete protocols whose 10-year retention ended
            // (§ 3 Abs. 2 Satz 4 NiSV, automatic deletion for electronic storage).
            _recurringJobManager.AddOrUpdate<NisvRetentionService>(
                "nisv-retention-cleanup",
                s => s.DeleteExpiredProtocolsAsync(),
                "30 2 * * *");

            // Daily 03:30 UTC — Nails: inspiration photos 30 days after the appointment.
            _recurringJobManager.AddOrUpdate<InspirationImageCleanupService>(
                "inspiration-image-cleanup",
                s => s.RunAsync(),
                "30 3 * * *");

            // Daily 03:15 UTC — Tattoo-Anfragen: delete old requests and their reference images.
            _recurringJobManager.AddOrUpdate<BookingRequestCleanupService>(
                "booking-request-cleanup",
                s => s.RunAsync(),
                "15 3 * * *");

            // Hourly — Pflegehinweise per email after completed appointments (Service.AftercareText).
            _recurringJobManager.AddOrUpdate<AftercareMailService>(
                "aftercare-mails",
                s => s.SendPendingAsync(),
                "15 * * * *");

            // Daily 08:00 UTC (09:00/10:00 in Germany) — "Kunden erinnern": automatic reminders for
            // studios that switched it on (TenantSettings.RecallAutoSend), consent only.
            _recurringJobManager.AddOrUpdate<RecallAutoSendService>(
                "recall-auto-send",
                s => s.SendDueRemindersAsync(),
                "0 8 * * *");

            // Daily 07:00 UTC — Agency only: team-report digest per TenantSettings.DigestFrequency
            // (Daily tenants every run, Weekly tenants only on Mondays).
            _recurringJobManager.AddOrUpdate<AdminDigestService>(
                "send-admin-digests",
                s => s.SendDigestsAsync(),
                Cron.Daily(7, 0));

            // Hourly — safety net for missed Mollie webhooks (re-polls Mollie directly)
            _recurringJobManager.AddOrUpdate<MollieReconciliationJob>(
                "mollie-reconciliation",
                j => j.ReconcileAsync(),
                Cron.Hourly());

            // Daily 02:00 UTC — finalize subscriptions whose CancelRequestedAt period has ended
            _recurringJobManager.AddOrUpdate<SubscriptionService>(
                "process-pending-cancellations",
                s => s.ProcessPendingCancellationsAsync(),
                Cron.Daily(2, 0));

            // Daily 10:00 UTC — dunning: warn on first PastDue, auto-cancel after grace period
            _recurringJobManager.AddOrUpdate<SubscriptionService>(
                "process-dunning",
                s => s.ProcessDunningAsync(),
                Cron.Daily(10, 0));

            // Daily 03:00 UTC — warn before and execute the 30-day operational-data purge.
            _recurringJobManager.AddOrUpdate<SubscriptionService>(
                "process-retention-expirations",
                s => s.ProcessRetentionExpirationsAsync(),
                Cron.Daily(3, 0));

            // Daily 00:30 UTC — roll TenantAiBudget into a new calendar month. AiUsageMeter also
            // does this inline on first use of a new month, so a missed run here never blocks AI.
            _recurringJobManager.AddOrUpdate<AiBudgetService>(
                "reset-ai-budget-period",
                s => s.ResetPeriodsAsync(),
                Cron.Daily(0, 30));

            // Daily 06:00 UTC — warn tenants at 80% of their AI budget, flag+audit at 100%. The
            // actual cutoff already happens in real time via IAiUsageGate; this is reporting only.
            _recurringJobManager.AddOrUpdate<AiBudgetService>(
                "check-ai-budget-thresholds",
                s => s.CheckThresholdsAsync(),
                Cron.Daily(6, 0));

            _logger.LogInformation("Hangfire jobs scheduled successfully");

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Stopping Hangfire job scheduler");
            return Task.CompletedTask;
        }
    }
}
