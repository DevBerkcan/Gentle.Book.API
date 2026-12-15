using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Configuration;

// "Kunden erinnern" (rhythm list, reminder emails, reminder-email consent): Professional and
// Agency, plus Trial (codebase convention — Trial shows every non-AI feature). Kundenakte,
// treatment notes and the "Neukunde" hint stay available on every plan. Data (consents,
// intervals) is kept on a downgrade; sending simply stops until the next upgrade.
public static class RecallGate
{
    public const string FeatureKey = "customer_reminders";
    public const string UpgradeMessage = "„Kunden erinnern“ ist in den Tarifen Pro und Agency enthalten.";

    public static bool IsAllowed(SubscriptionPlan plan) =>
        plan is SubscriptionPlan.Trial or SubscriptionPlan.Professional or SubscriptionPlan.Agency;

    /// <summary>AI-written reminders: GentleBook pays the OpenAI usage, so — like the AI Finder —
    /// only the paid Pro/Agency plans, not Trial.</summary>
    public static bool IsAiAllowed(SubscriptionPlan plan) =>
        plan is SubscriptionPlan.Professional or SubscriptionPlan.Agency;

    public static async Task<SubscriptionPlan> GetPlanAsync(GentleBookDbContext db, Guid tenantId) =>
        await db.Subscriptions.IgnoreQueryFilters()
            .Where(s => s.TenantId == tenantId)
            .Select(s => (SubscriptionPlan?)s.Plan)
            .FirstOrDefaultAsync() ?? SubscriptionPlan.Trial;

    public static async Task<bool> IsAllowedAsync(GentleBookDbContext db, Guid tenantId) =>
        IsAllowed(await GetPlanAsync(db, tenantId));
}
