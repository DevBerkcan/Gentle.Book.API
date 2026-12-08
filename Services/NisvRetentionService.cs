// Services/NisvRetentionService.cs
// § 3 Abs. 2 Satz 4 NiSV: Beratungsprotokolle/Einverständniserklärungen are to be deleted
// "unverzüglich am Ende des Jahres, in dem die Frist endet"; for electronic storage, automatic
// deletion must be used. Treatment records follow the same 10-year period (they are part of the
// same documentation). Runs daily; NisvConsultation.DeleteAfter / NisvTreatmentRecord.DeleteAfter
// hold 31.12. of the final year, so everything is gone on 01.01. of the following year.
using GentleBook.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

public class NisvRetentionService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<NisvRetentionService> _logger;

    public NisvRetentionService(IServiceScopeFactory scopeFactory, ILogger<NisvRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task DeleteExpiredProtocolsAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GentleBookDbContext>();
        var (consultations, treatments) = await DeleteExpiredAsync(db, DateOnly.FromDateTime(DateTime.UtcNow));
        if (consultations + treatments > 0)
            _logger.LogInformation("NiSV retention: deleted {Consultations} consultations and {Treatments} treatment records.", consultations, treatments);
    }

    /// <summary>Deletes every protocol whose DeleteAfter lies before <paramref name="today"/>. Separate for tests.</summary>
    public static async Task<(int Consultations, int Treatments)> DeleteExpiredAsync(GentleBookDbContext db, DateOnly today)
    {
        // Fetch-then-remove (not ExecuteDelete) so this stays testable on the InMemory provider.
        var consultations = await db.NisvConsultations.IgnoreQueryFilters().Where(c => c.DeleteAfter < today).ToListAsync();
        var treatments = await db.NisvTreatmentRecords.IgnoreQueryFilters().Where(r => r.DeleteAfter < today).ToListAsync();
        db.NisvTreatmentRecords.RemoveRange(treatments);
        db.NisvConsultations.RemoveRange(consultations);
        await db.SaveChangesAsync();
        return (consultations.Count, treatments.Count);
    }
}
