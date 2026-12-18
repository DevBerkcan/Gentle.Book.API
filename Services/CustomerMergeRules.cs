// Services/CustomerMergeRules.cs
// "Kundenkarten zusammenführen": the studio finds duplicate Kundenkarten (same e-mail, same phone,
// or same name) and merges one into the other. Everything that hangs off the duplicate — bookings,
// treatment packages, vouchers/stamp card, loyalty points, reviews, referrals, AI conversations —
// moves to the kept record. Nothing is deleted: the duplicate row stays, anonymized and marked
// MergedIntoCustomerId, and is hidden from lists and search.
using System.Data;
using System.Text.RegularExpressions;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

public record DuplicateCustomerMember(
    Guid Id, string FirstName, string LastName, string? Email, string? Phone,
    int BookingCount, DateTime CreatedAt, DateTime? LastVisit);

public record DuplicateCustomerGroup(
    List<string> Reasons, Guid SuggestedKeepId, List<DuplicateCustomerMember> Customers);

public record CustomerMergeResult(
    Guid KeptCustomerId, Guid MergedCustomerId, int MovedBookings, int MovedPackages,
    int MovedVouchers, int MovedReviews, int MovedReferrals, int MovedLoyaltyTransactions);

public static partial class CustomerMergeRules
{
    public const string ReasonEmail = "email";
    public const string ReasonPhone = "phone";
    public const string ReasonName = "name";

    public static string? NormalizeEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();

    /// <summary>Digits only; +49/0049/49-prefixed mobile numbers collapse to the national 0-form.</summary>
    public static string? NormalizePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var digits = NonDigits().Replace(phone, "");
        if (digits.StartsWith("0049")) digits = "0" + digits[4..];
        else if (digits.StartsWith("49") && phone.TrimStart().StartsWith("+")) digits = "0" + digits[2..];
        return digits.Length >= 6 ? digits : null;
    }

    public static string? NormalizeName(string first, string last)
    {
        var n = WhiteSpace().Replace($"{first} {last}".Trim().ToLowerInvariant(), " ");
        return n.Length >= 3 ? n : null;
    }

    private static bool IsActive(Customer c) =>
        c.MergedIntoCustomerId == null && !(c.FirstName == "Gelöschter" && c.LastName == "Kunde");

    public static async Task<List<DuplicateCustomerGroup>> FindDuplicatesAsync(GentleBookDbContext db, Guid tenantId)
    {
        var customers = await db.Customers
            .Where(c => c.TenantId == tenantId && c.MergedIntoCustomerId == null)
            .Select(c => new
            {
                c.Id, c.FirstName, c.LastName, c.Email, c.Phone, c.CreatedAt, c.LastVisit,
                BookingCount = c.Bookings.Count(),
            })
            .Take(10_000)
            .ToListAsync();
        customers = customers.Where(c => !(c.FirstName == "Gelöschter" && c.LastName == "Kunde")).ToList();

        // Union-find over the three keys.
        var parent = customers.ToDictionary(c => c.Id, c => c.Id);
        Guid Find(Guid x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        var reasons = new Dictionary<Guid, HashSet<string>>();
        void Link(IEnumerable<Guid> ids, string reason)
        {
            var list = ids.ToList();
            if (list.Count < 2) return;
            foreach (var id in list.Skip(1)) parent[Find(id)] = Find(list[0]);
            foreach (var id in list) (reasons.TryGetValue(id, out var r) ? r : reasons[id] = new()).Add(reason);
        }
        foreach (var g in customers.GroupBy(c => NormalizeEmail(c.Email)).Where(g => g.Key != null)) Link(g.Select(c => c.Id), ReasonEmail);
        foreach (var g in customers.GroupBy(c => NormalizePhone(c.Phone)).Where(g => g.Key != null)) Link(g.Select(c => c.Id), ReasonPhone);
        foreach (var g in customers.GroupBy(c => NormalizeName(c.FirstName, c.LastName)).Where(g => g.Key != null)) Link(g.Select(c => c.Id), ReasonName);

        return customers
            .Where(c => reasons.ContainsKey(c.Id))
            .GroupBy(c => Find(c.Id))
            .Where(g => g.Count() > 1)
            .Select(g =>
            {
                var members = g.OrderByDescending(c => c.BookingCount).ThenBy(c => c.CreatedAt).ToList();
                return new DuplicateCustomerGroup(
                    members.SelectMany(c => reasons[c.Id]).Distinct().OrderBy(r => r).ToList(),
                    members[0].Id,
                    members.Select(c => new DuplicateCustomerMember(c.Id, c.FirstName, c.LastName, c.Email, c.Phone, c.BookingCount, c.CreatedAt, c.LastVisit)).ToList());
            })
            // Strong matches (e-mail/phone) first, then by size.
            .OrderBy(g => g.Reasons.SequenceEqual(new[] { ReasonName }) ? 1 : 0)
            .ThenByDescending(g => g.Customers.Count)
            .Take(200)
            .ToList();
    }

    /// <summary>Merges <paramref name="sourceId"/> into <paramref name="targetId"/>. Throws
    /// KeyNotFoundException (unknown/other studio) or InvalidOperationException (not allowed).</summary>
    public static async Task<CustomerMergeResult> MergeAsync(GentleBookDbContext db, Guid tenantId, Guid targetId, Guid sourceId)
    {
        if (targetId == sourceId) throw new InvalidOperationException("Eine Kundenkarte kann nicht mit sich selbst zusammengeführt werden.");

        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable)
            : null;

        var target = await db.Customers.FirstOrDefaultAsync(c => c.Id == targetId && c.TenantId == tenantId)
            ?? throw new KeyNotFoundException("Kundenkarte nicht gefunden");
        var source = await db.Customers.FirstOrDefaultAsync(c => c.Id == sourceId && c.TenantId == tenantId)
            ?? throw new KeyNotFoundException("Kundenkarte nicht gefunden");
        if (!IsActive(target) || !IsActive(source))
            throw new InvalidOperationException("Gelöschte oder bereits zusammengeführte Kundenkarten können nicht zusammengeführt werden.");

        var now = DateTime.UtcNow;

        var bookings = await db.Bookings.Where(b => b.CustomerId == sourceId && b.TenantId == tenantId).ToListAsync();
        foreach (var b in bookings) b.CustomerId = targetId;

        var packages = await db.TreatmentPackages.Where(p => p.CustomerId == sourceId && p.TenantId == tenantId).ToListAsync();
        foreach (var p in packages) { p.CustomerId = targetId; p.UpdatedAt = now; }

        var vouchers = await db.Vouchers.Where(v => v.CustomerId == sourceId && v.TenantId == tenantId).ToListAsync();
        foreach (var v in vouchers) v.CustomerId = targetId;

        var reviews = await db.Reviews.Where(r => r.CustomerId == sourceId && r.TenantId == tenantId).ToListAsync();
        foreach (var r in reviews) r.CustomerId = targetId;

        var loyalty = await db.LoyaltyPointsTransactions.Where(l => l.CustomerId == sourceId && l.TenantId == tenantId).ToListAsync();
        foreach (var l in loyalty) l.CustomerId = targetId;

        var conversations = await db.AiConversations.Where(c => c.CustomerId == sourceId && c.TenantId == tenantId).ToListAsync();
        foreach (var c in conversations) c.CustomerId = targetId;

        // NiSV protocols follow the person (10-year retention). Their CustomerName snapshot is
        // kept as documented at the time — never rewritten.
        var nisvConsultations = await db.NisvConsultations.Where(c => c.CustomerId == sourceId && c.TenantId == tenantId).ToListAsync();
        foreach (var c in nisvConsultations) c.CustomerId = targetId;
        var nisvTreatments = await db.NisvTreatmentRecords.Where(r => r.CustomerId == sourceId && r.TenantId == tenantId).ToListAsync();
        foreach (var r in nisvTreatments) r.CustomerId = targetId;

        // Farbkartei (Friseur): formulas belong to the person.
        var colorRecords = await db.ColorRecords.Where(r => r.CustomerId == sourceId && r.TenantId == tenantId).ToListAsync();
        foreach (var r in colorRecords) r.CustomerId = targetId;
        var prescriptions = await db.Prescriptions.Where(r => r.CustomerId == sourceId && r.TenantId == tenantId).ToListAsync();
        foreach (var r in prescriptions) r.CustomerId = targetId;
        target.InsuranceType ??= source.InsuranceType;

        // Referrals: ReferredCustomerId is unique, and a merge must never turn into a self-referral.
        // Rows that cannot move stay on the (anonymized) duplicate as history.
        var movedReferrals = 0;
        var targetAlreadyReferred = await db.Referrals.AnyAsync(r => r.ReferredCustomerId == targetId);
        var asReferred = await db.Referrals.Where(r => r.ReferredCustomerId == sourceId && r.TenantId == tenantId).ToListAsync();
        foreach (var r in asReferred)
        {
            if (targetAlreadyReferred || r.ReferrerCustomerId == targetId) continue;
            r.ReferredCustomerId = targetId; movedReferrals++;
        }
        var asReferrer = await db.Referrals.Where(r => r.ReferrerCustomerId == sourceId && r.TenantId == tenantId).ToListAsync();
        foreach (var r in asReferrer)
        {
            if (r.ReferredCustomerId == targetId) continue;
            r.ReferrerCustomerId = targetId; movedReferrals++;
        }

        // Profile: keep the target's data, fill gaps from the duplicate, add up the counters.
        var takeEmail = string.IsNullOrWhiteSpace(target.Email) && !string.IsNullOrWhiteSpace(source.Email);
        if (takeEmail) { target.Email = source.Email; target.IsEmailVerified = source.IsEmailVerified; }
        if (string.IsNullOrWhiteSpace(target.Phone)) target.Phone = source.Phone;
        if (!string.IsNullOrWhiteSpace(source.Notes) && source.Notes != target.Notes)
            target.Notes = string.IsNullOrWhiteSpace(target.Notes) ? source.Notes : $"{target.Notes}\n\n{source.Notes}";
        target.EmployeeId ??= source.EmployeeId;
        target.TotalBookings += source.TotalBookings;
        target.NoShowCount += source.NoShowCount;
        target.LoyaltyPoints += source.LoyaltyPoints;
        if (source.LastVisit > (target.LastVisit ?? DateTime.MinValue)) target.LastVisit = source.LastVisit;
        if (source.ConsentGivenAt != null && (target.ConsentGivenAt == null || source.ConsentGivenAt < target.ConsentGivenAt))
            target.ConsentGivenAt = source.ConsentGivenAt;
        // Reminder-email consent belongs to an email address: only carry it over when the kept
        // record ends up with the duplicate's address, and never over a newer opt-out.
        var sameAddress = !string.IsNullOrWhiteSpace(source.Email) && string.Equals(target.Email?.Trim(), source.Email.Trim(), StringComparison.OrdinalIgnoreCase);
        if (sameAddress && source.MarketingConsentAt != null && target.MarketingConsentAt == null
            && (target.MarketingOptOutAt == null || target.MarketingOptOutAt < source.MarketingConsentAt))
        {
            target.MarketingConsentAt = source.MarketingConsentAt;
            target.MarketingConsentSource = source.MarketingConsentSource;
            target.MarketingOptOutAt = null;
        }
        if (sameAddress && source.MarketingOptOutAt != null && source.MarketingOptOutAt > (target.MarketingConsentAt ?? DateTime.MinValue))
        {
            target.MarketingConsentAt = null;
            target.MarketingConsentSource = null;
            target.MarketingOptOutAt = source.MarketingOptOutAt;
        }
        if (source.LastRecallSentAt > (target.LastRecallSentAt ?? DateTime.MinValue)) target.LastRecallSentAt = source.LastRecallSentAt;
        target.UpdatedAt = now;

        // Links already sent to the duplicate keep working if the kept record has none yet.
        var carryPass = target.PassToken == null ? source.PassToken : null;
        var carryCode = target.ReferralCode == null ? source.ReferralCode : null;
        var carryMarketingToken = sameAddress && target.MarketingToken == null ? source.MarketingToken : null;

        source.FirstName = "Zusammengeführt";
        source.LastName = "";
        source.Email = null;
        source.Phone = null;
        source.Notes = null;
        source.EmailVerificationToken = null;
        source.EmailVerificationTokenExpiry = null;
        source.IsEmailVerified = false;
        source.PassToken = null;
        source.ReferralCode = null;
        CustomerMarketingRules.ClearForErasure(source);
        source.MarketingOptOutAt = null;
        source.LoyaltyPoints = 0;
        source.TotalBookings = 0;
        source.NoShowCount = 0;
        source.MergedIntoCustomerId = targetId;
        source.MergedAt = now;
        source.UpdatedAt = now;
        await db.SaveChangesAsync(); // frees the unique pass token / referral code first

        if (carryPass != null || carryCode != null || carryMarketingToken != null)
        {
            if (carryPass != null) target.PassToken = carryPass;
            if (carryCode != null) target.ReferralCode = carryCode;
            if (carryMarketingToken != null) target.MarketingToken = carryMarketingToken;
            await db.SaveChangesAsync();
        }

        if (tx != null) await tx.CommitAsync();

        return new CustomerMergeResult(targetId, sourceId, bookings.Count, packages.Count, vouchers.Count,
            reviews.Count, movedReferrals, loyalty.Count);
    }

    [GeneratedRegex(@"\D")]
    private static partial Regex NonDigits();
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
