// Services/BookingRequestCleanupService.cs
// Datensparsamkeit für Anfragen (Tattoo): reference images are personal (often body photos).
// Daily: closed requests (Accepted/Declined/Archived) older than 180 days and every request
// older than 365 days are deleted with their images; image folders without a request row
// (customer erased, studio purged) are removed as well.
using GentleBook.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

public class BookingRequestCleanupService
{
    public const int ClosedRetentionDays = 180;
    public const int MaxRetentionDays = 365;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly BookingRequestStorage _storage;
    private readonly ILogger<BookingRequestCleanupService> _logger;

    public BookingRequestCleanupService(IServiceScopeFactory scopeFactory, BookingRequestStorage storage, ILogger<BookingRequestCleanupService> logger)
    {
        _scopeFactory = scopeFactory;
        _storage = storage;
        _logger = logger;
    }

    public async Task RunAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GentleBookDbContext>();
        var removed = await DeleteExpiredAsync(db, _storage, DateTime.UtcNow);
        if (removed > 0) _logger.LogInformation("Request cleanup: deleted {Count} old requests", removed);
        _storage.DeleteOrphanFolders(await db.BookingRequests.IgnoreQueryFilters().Select(r => r.Id).ToListAsync());
    }

    public static Task<int> DeleteExpiredAsync(GentleBookDbContext db, BookingRequestStorage storage, DateTime nowUtc)
    {
        var closedBefore = nowUtc.AddDays(-ClosedRetentionDays);
        var anyBefore = nowUtc.AddDays(-MaxRetentionDays);
        return storage.DeleteRequestsAsync(db, db.BookingRequests.IgnoreQueryFilters().Where(r =>
            (r.Status != "New" && r.Status != "Answered" && r.UpdatedAt < closedBefore) || r.CreatedAt < anyBefore));
    }
}
