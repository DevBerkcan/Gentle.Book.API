namespace GentleBook.Api.Data.Entities;

/// <summary>
/// Farbkartei (Friseur): one colour formula ("Rezeptur") applied to a customer — technique,
/// brand, shades with amounts, developer, mixing ratio, processing time and the result — so the
/// next colouring can start from it ("Letzte Rezeptur übernehmen"). Hairdresser studios only
/// (Configuration/IndustryFeatures.ColorRecords). Not a legal record: editable, and deleted
/// together with the customer's other notes on a GDPR erasure.
/// </summary>
public class ColorRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;

    /// <summary>The appointment it was used in (optional, plain reference — bookings may be deleted).</summary>
    public Guid? BookingId { get; set; }
    /// <summary>Who mixed it (optional, plain reference + name snapshot).</summary>
    public Guid? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }

    public DateOnly AppliedOn { get; set; }
    /// <summary>e.g. Ansatz, Komplettfarbe, Strähnen, Balayage, Tönung, Blondierung, Gloss/Toner, Sonstiges.</summary>
    public string Technique { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public List<ColorComponent> Components { get; set; } = new();
    /// <summary>Oxidant / Entwickler, e.g. "6 %".</summary>
    public string? Developer { get; set; }
    /// <summary>e.g. "1:1", "1:2".</summary>
    public string? MixRatio { get; set; }
    public int? ProcessingMinutes { get; set; }
    /// <summary>Where it was applied, e.g. Ansatz, Längen und Spitzen, Oberkopf.</summary>
    public string? Area { get; set; }
    /// <summary>Ausgangsfarbe / natural base, e.g. "6 / 30 % grau".</summary>
    public string? BaseShade { get; set; }
    public string? TargetShade { get; set; }
    public string? Result { get; set; }
    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One shade of a formula, e.g. "7.1" with "30 g". Stored as JSON inside the record.</summary>
public class ColorComponent
{
    public string Shade { get; set; } = string.Empty;
    public string? Amount { get; set; }
}
