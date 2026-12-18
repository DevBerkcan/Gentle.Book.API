// Services/AftercareMailService.cs
// Pflegehinweise nach dem Termin: hourly, every booking that was completed recently and whose
// service has an AftercareText gets that text by email (once — Booking.AftercareSentAt). This is
// part of the treatment (service information), not advertising, so no marketing consent is needed.
// Only bookings of the last 3 days are considered, so switching it on never mails old customers.
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

public class AftercareMailService
{
    public const int LookbackDays = 3;
    public const int MaxPerRun = 300;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AftercareMailService> _logger;

    public AftercareMailService(IServiceScopeFactory scopeFactory, ILogger<AftercareMailService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task SendPendingAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GentleBookDbContext>();
        var jobs = scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>();
        var count = await QueuePendingAsync(db, jobs, DateOnly.FromDateTime(DateTime.UtcNow));
        if (count > 0) _logger.LogInformation("Aftercare: queued {Count} emails", count);
    }

    /// <summary>Marks and queues the pending aftercare emails. Separate for tests.</summary>
    public static async Task<int> QueuePendingAsync(GentleBookDbContext db, IBackgroundJobClient jobs, DateOnly today)
    {
        var from = today.AddDays(-LookbackDays);
        var bookings = await db.Bookings.IgnoreQueryFilters()
            .Where(b => b.Status == BookingStatus.Completed && b.AftercareSentAt == null
                        && b.BookingDate >= from && b.BookingDate <= today
                        && b.Service.AftercareText != null && b.Service.AftercareText != ""
                        && b.Customer.Email != null && b.Customer.MergedIntoCustomerId == null)
            .OrderBy(b => b.BookingDate)
            .Take(MaxPerRun)
            .ToListAsync();
        if (bookings.Count == 0) return 0;

        var now = DateTime.UtcNow;
        foreach (var b in bookings) b.AftercareSentAt = now;
        await db.SaveChangesAsync();
        foreach (var b in bookings)
        {
            var id = b.Id;
            jobs.Enqueue<EmailService>(s => s.SendAftercareEmailAsync(id));
        }
        return bookings.Count;
    }
}
