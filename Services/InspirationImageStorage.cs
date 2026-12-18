using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

/// <summary>
/// Inspirationsfotos (Nails): private storage ContentRoot/uploads/private/bookings/{tenant}/{booking}/ —
/// not under wwwroot, inside an "uploads" folder (untouched by deploys, excluded from the public backup).
/// Deleted 30 days after the appointment (InspirationImageCleanupService).
/// </summary>
public class InspirationImageStorage
{
    public const int MaxFiles = 3;
    public const long MaxBytesPerFile = 8 * 1024 * 1024;
    public const int UploadWindowMinutes = 60;
    public const int RetentionDaysAfterAppointment = 30;

    private readonly string _root;

    public InspirationImageStorage(IWebHostEnvironment env) : this(Path.Combine(env.ContentRootPath, "uploads", "private", "bookings")) { }
    public InspirationImageStorage(string root) => _root = root;

    public string FolderFor(Guid tenantId, Guid bookingId) => Path.Combine(_root, tenantId.ToString("N"), bookingId.ToString("N"));

    public string? PathFor(Booking b, string fileName)
    {
        if (!b.InspirationImages.Contains(fileName) || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..")) return null;
        var path = Path.Combine(FolderFor(b.TenantId, b.Id), fileName);
        return File.Exists(path) ? path : null;
    }

    public async Task<string> SaveAsync(Guid tenantId, Guid bookingId, Stream content, string extension, CancellationToken ct)
    {
        var folder = FolderFor(tenantId, bookingId);
        Directory.CreateDirectory(folder);
        var name = $"{Guid.NewGuid():N}{extension}";
        await using var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew);
        await content.CopyToAsync(file, ct);
        return name;
    }

    public void DeleteFolder(Guid tenantId, Guid bookingId)
    {
        var folder = FolderFor(tenantId, bookingId);
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    /// <summary>Old appointments: images deleted, list cleared. Folders of bookings without images (erased customers) go too.</summary>
    public async Task<int> CleanupAsync(GentleBookDbContext db, DateOnly today)
    {
        var cutoff = today.AddDays(-RetentionDaysAfterAppointment);
        var old = await db.Bookings.IgnoreQueryFilters()
            .Where(b => b.BookingDate < cutoff && b.InspirationImages.Count > 0)
            .ToListAsync();
        foreach (var b in old)
        {
            DeleteFolder(b.TenantId, b.Id);
            b.InspirationImages = new();
        }
        await db.SaveChangesAsync();

        if (Directory.Exists(_root))
        {
            var withImages = (await db.Bookings.IgnoreQueryFilters().Where(b => b.InspirationImages.Count > 0).Select(b => b.Id).ToListAsync())
                .Select(id => id.ToString("N")).ToHashSet();
            foreach (var tenantDir in Directory.GetDirectories(_root))
                foreach (var dir in Directory.GetDirectories(tenantDir))
                    if (!withImages.Contains(Path.GetFileName(dir)) && Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddHours(-2))
                        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
        return old.Count;
    }
}

/// <summary>Daily job wrapper for InspirationImageStorage.CleanupAsync.</summary>
public class InspirationImageCleanupService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InspirationImageStorage _storage;

    public InspirationImageCleanupService(IServiceScopeFactory scopeFactory, InspirationImageStorage storage)
    {
        _scopeFactory = scopeFactory;
        _storage = storage;
    }

    public async Task RunAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GentleBookDbContext>();
        await _storage.CleanupAsync(db, CustomerMarketingRules.StudioNow().today);
    }
}
