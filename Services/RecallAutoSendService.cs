// Services/RecallAutoSendService.cs
// Automatischer Versand der Terminerinnerungen: once a day, for every studio that switched it
// on (TenantSettings.RecallAutoSend) and whose plan includes "Kunden erinnern" (RecallGate),
// remind every customer who is due according to their rhythm and has confirmed consent.
// Same rules as the manual "Erinnerung senden": one reminder per visit (LastRecallSentAt),
// never twice within 7 days, max. 200 per studio and day.
using GentleBook.Api.Configuration;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

public class RecallAutoSendService
{
    /// <summary>Customers overdue for longer than this are left to the studio (manual list) —
    /// switching auto-send on must not mail everyone who stopped coming years ago.</summary>
    public const int MaxOverdueDays = 60;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RecallAutoSendService> _logger;

    public RecallAutoSendService(IServiceScopeFactory scopeFactory, ILogger<RecallAutoSendService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task SendDueRemindersAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GentleBookDbContext>();
        var jobs = scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>();
        var (today, now) = CustomerMarketingRules.StudioNow();

        var tenantIds = await db.TenantSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.RecallAutoSend)
            .Select(s => s.TenantId)
            .ToListAsync();

        foreach (var tenantId in tenantIds)
        {
            try
            {
                var queued = await RunForTenantAsync(db, jobs, tenantId, today, now);
                if (queued > 0)
                    _logger.LogInformation("Recall auto-send: queued {Count} reminders for tenant {TenantId}", queued, tenantId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Recall auto-send failed for tenant {TenantId}", tenantId);
            }
        }
    }

    /// <summary>Queues the reminders for one studio and returns how many. Separate for tests.</summary>
    public static async Task<int> RunForTenantAsync(GentleBookDbContext db, IBackgroundJobClient jobs, Guid tenantId, DateOnly today, TimeOnly now)
    {
        var tenant = await db.Tenants.IgnoreQueryFilters().Include(t => t.Subscription).AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId);
        if (tenant == null || !tenant.IsActive || tenant.Subscription?.IsAccessAllowed != true) return 0;
        if (!RecallGate.IsAllowed(tenant.Subscription.Plan)) return 0;

        var customers = await db.Customers.IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId && c.MergedIntoCustomerId == null
                        && c.MarketingConsentAt != null && c.Email != null)
            .ToListAsync();
        if (customers.Count == 0) return 0;

        var recall = await CustomerMarketingRules.ComputeForCustomersAsync(db, tenantId, customers, today, now);
        var cutoff = DateTime.UtcNow.AddDays(-7);
        var toSend = customers
            .Where(CustomerMarketingRules.IsMailable)
            .Where(c => recall[c.Id] is { Status: "Due", DueOn: { } due } && today.DayNumber - due.DayNumber <= MaxOverdueDays)
            .Where(c => c.LastRecallSentAt == null || c.LastRecallSentAt < cutoff)
            .OrderBy(c => recall[c.Id].DueOn)
            .Take(CustomerMarketingRules.MaxRecipientsPerSend)
            .ToList();
        if (toSend.Count == 0) return 0;

        var sentAt = DateTime.UtcNow;
        foreach (var c in toSend) c.LastRecallSentAt = sentAt;
        await db.SaveChangesAsync();
        foreach (var c in toSend)
        {
            var id = c.Id;
            jobs.Enqueue<EmailService>(s => s.SendRecallEmailAsync(id));
        }
        return toSend.Count;
    }
}
