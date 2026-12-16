using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

/// <summary>
/// Private file storage for request reference images: ContentRoot/uploads/private/requests/{tenant}/{request}/.
/// Deliberately NOT under wwwroot (never served as static files) and inside an "uploads" folder,
/// which the deploy workflow neither overwrites nor copies into its (public) backup artifact.
/// </summary>
public class BookingRequestStorage
{
    public const int MaxFiles = 5;
    public const long MaxBytesPerFile = 8 * 1024 * 1024;

    public static readonly IReadOnlyDictionary<string, string> AllowedTypes = new Dictionary<string, string>
    {
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/webp"] = ".webp",
    };

    private readonly string _root;

    public BookingRequestStorage(IWebHostEnvironment env) : this(Path.Combine(env.ContentRootPath, "uploads", "private", "requests")) { }

    public BookingRequestStorage(string root) => _root = root;

    public string FolderFor(Guid tenantId, Guid requestId) => Path.Combine(_root, tenantId.ToString("N"), requestId.ToString("N"));

    /// <summary>Returns the full path only for a file that belongs to the request (no path tricks).</summary>
    public string? PathFor(BookingRequest r, string fileName)
    {
        if (!r.ImageFiles.Contains(fileName) || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..")) return null;
        var path = Path.Combine(FolderFor(r.TenantId, r.Id), fileName);
        return File.Exists(path) ? path : null;
    }

    public async Task<string> SaveAsync(Guid tenantId, Guid requestId, Stream content, string extension, CancellationToken ct)
    {
        var folder = FolderFor(tenantId, requestId);
        Directory.CreateDirectory(folder);
        var name = $"{Guid.NewGuid():N}{extension}";
        await using var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew);
        await content.CopyToAsync(file, ct);
        return name;
    }

    public void DeleteRequestFiles(Guid tenantId, Guid requestId)
    {
        var folder = FolderFor(tenantId, requestId);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    public void DeleteTenantFiles(Guid tenantId)
    {
        var folder = Path.Combine(_root, tenantId.ToString("N"));
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>Removes image folders whose request row no longer exists (erased customer, purged studio).</summary>
    public void DeleteOrphanFolders(IReadOnlyCollection<Guid> existingRequestIds)
    {
        if (!Directory.Exists(_root)) return;
        var existing = existingRequestIds.Select(id => id.ToString("N")).ToHashSet();
        foreach (var tenantDir in Directory.GetDirectories(_root))
        {
            foreach (var requestDir in Directory.GetDirectories(tenantDir))
                // Skip folders written in the last hour: images are saved just before the row is inserted.
                if (!existing.Contains(Path.GetFileName(requestDir)) && Directory.GetLastWriteTimeUtc(requestDir) < DateTime.UtcNow.AddHours(-1))
                    try { Directory.Delete(requestDir, recursive: true); } catch (IOException) { }
            if (!Directory.EnumerateFileSystemEntries(tenantDir).Any())
                try { Directory.Delete(tenantDir); } catch (IOException) { }
        }
    }

    /// <summary>Deletes requests (rows + images) matching the predicate.</summary>
    public async Task<int> DeleteRequestsAsync(GentleBookDbContext db, IQueryable<BookingRequest> query)
    {
        var list = await query.ToListAsync();
        foreach (var r in list)
        {
            try { DeleteRequestFiles(r.TenantId, r.Id); } catch (IOException) { /* folder in use — row still goes */ }
        }
        db.BookingRequests.RemoveRange(list);
        await db.SaveChangesAsync();
        return list.Count;
    }
}
