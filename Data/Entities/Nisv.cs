// Data/Entities/Nisv.cs
// NiSV-Modul (Verordnung zum Schutz vor schädlichen Wirkungen nichtionisierender Strahlung bei
// der Anwendung am Menschen) for Beauty studios using Laser/IPL, HF, Ultraschall or EMS.
// See Configuration/NisvGate.cs for plan/industry gating and the legal background.
//
// Retention design: Beratungsprotokoll + Einverständnis must be kept 10 years (§ 3 Abs. 2 NiSV),
// longer than a customer, employee, service or booking may live. So every record stores a
// SNAPSHOT of the names it refers to, and references to Employee/Service/Booking/Device are plain
// Guid columns WITHOUT a database foreign key — deleting an employee or a service, or a booking,
// never breaks or deletes a protocol. Only the Customer reference is a real FK (Restrict):
// customers are anonymized on erasure, never hard-deleted outside a full tenant purge, and the
// tenant purge removes NiSV rows first. Records are immutable once written; a mistake is marked
// void (VoidedAt + reason) instead of edited or deleted. NisvRetentionService removes them after
// DeleteAfter.
namespace GentleBook.Api.Data.Entities;

public enum NisvTechnology
{
    /// <summary>§ 5 NiSV — Laser und intensive Lichtquellen (IPL).</summary>
    LaserIpl,
    /// <summary>§ 6 NiSV — Hochfrequenz (HF/Radiofrequenz).</summary>
    HighFrequency,
    /// <summary>§ 9 NiSV — Ultraschall.</summary>
    Ultrasound,
    /// <summary>§ 7 Abs. 3 NiSV — Nerven-, Muskel- oder Magnetfeldstimulation an Gesicht/Halsvorderseite.</summary>
    StimulationFace,
    /// <summary>§ 7 Abs. 1 NiSV — EMS zum Muskelaufbau / zur Muskelstraffung (Körper).</summary>
    MuscleStimulation,
}

/// <summary>Fachkunde-Nachweis of one employee for one technology (§§ 4–7, 9 NiSV).</summary>
public class NisvQualification
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid EmployeeId { get; set; }
    public NisvTechnology Technology { get; set; }

    /// <summary>Date of the Fachkunde exam or the last Aktualisierungsschulung.</summary>
    public DateOnly CertifiedOn { get; set; }
    /// <summary>Aktualisierung due date — by default CertifiedOn + 5 years (§ 4 Abs. 3 NiSV).</summary>
    public DateOnly ValidUntil { get; set; }

    public string? CertificationBody { get; set; }
    public string? CertificateNumber { get; set; }
    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Employee Employee { get; set; } = null!;
}

/// <summary>One NiSV device (Anlage) — the "Gerätebuch" header (§ 3 Abs. 2 Satz 1–2 NiSV).</summary>
public class NisvDevice
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public NisvTechnology Technology { get; set; }

    public string Name { get; set; } = string.Empty;
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string? Location { get; set; }

    public DateOnly? InstalledOn { get; set; }
    /// <summary>Anzeige bei der zuständigen Behörde (§ 3 Abs. 3 NiSV, spätestens 2 Wochen vor Inbetriebnahme).</summary>
    public DateOnly? ReportedToAuthorityOn { get; set; }
    public string? AuthorityName { get; set; }

    /// <summary>Set when the device is taken out of service. The Gerätebuch must be kept 3 years after the last use.</summary>
    public DateOnly? DecommissionedOn { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<NisvDeviceLogEntry> LogEntries { get; set; } = new List<NisvDeviceLogEntry>();
}

public enum NisvDeviceLogType
{
    /// <summary>§ 3 Abs. 2 Nr. 2 — Installationsprüfung.</summary>
    Installation,
    /// <summary>§ 3 Abs. 2 Nr. 3 — Einweisung der anwendenden Person.</summary>
    Briefing,
    /// <summary>§ 3 Abs. 2 Nr. 4 — Inspektion / Wartung.</summary>
    Maintenance,
    /// <summary>§ 3 Abs. 2 Nr. 5 — Instandsetzung / Reparatur.</summary>
    Repair,
    /// <summary>§ 3 Abs. 2 Nr. 6 — Funktionsstörung.</summary>
    Malfunction,
    /// <summary>§ 3 Abs. 2 Nr. 6 — Bedienungsfehler.</summary>
    OperatingError,
    Other,
}

public class NisvDeviceLogEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid DeviceId { get; set; }
    public NisvDeviceLogType Type { get; set; }
    public DateOnly OccurredOn { get; set; }
    public string Description { get; set; } = string.Empty;
    /// <summary>Person or company that performed it (technician, service company, trainer).</summary>
    public string? PerformedBy { get; set; }
    /// <summary>For Briefing: the employee who was briefed (no FK, name snapshot below).</summary>
    public Guid? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Guid? CreatedByUserId { get; set; }

    public NisvDevice Device { get; set; } = null!;
}

/// <summary>
/// Beratungsprotokoll + Einverständniserklärung (§ 3 Abs. 1 Nr. 6, Abs. 2 Satz 3 ff. NiSV).
/// One per customer and technology before the first treatment (and again whenever the plan changes).
/// </summary>
public class NisvConsultation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid CustomerId { get; set; }
    public NisvTechnology Technology { get; set; }

    // Snapshots — stay readable after the customer was anonymized or the service/employee deleted.
    public string CustomerName { get; set; } = string.Empty;
    public DateOnly? CustomerBirthDate { get; set; }
    public Guid? ServiceId { get; set; }
    public string? ServiceName { get; set; }
    public Guid? EmployeeId { get; set; }
    public string ConsultantName { get; set; } = string.Empty;

    public DateTime ConsultedAt { get; set; } = DateTime.UtcNow;

    // § 3 Abs. 1 Nr. 6 lit. a–e: each topic must be confirmed as explained.
    public bool ExplainedProcedure { get; set; }      // a) Anwendung und Wirkungen
    public bool ExplainedRisks { get; set; }          // b) Risiken und Nebenwirkungen
    public bool ExplainedAlternatives { get; set; }   // c) Alternativen
    public string TreatmentPlan { get; set; } = string.Empty; // d) individueller Behandlungsplan
    public bool MedicalClarificationAdvised { get; set; }     // e) ärztliche Abklärung empfohlen
    public string? MedicalClarificationNote { get; set; }

    /// <summary>Kontraindikationen / Ausschlusskriterien checked (free text: what was asked/found).</summary>
    public string? ContraindicationNotes { get; set; }
    public string? Notes { get; set; }

    // Einverständniserklärung
    public bool ConsentGiven { get; set; }
    public string ConsentSignerName { get; set; } = string.Empty;
    /// <summary>Handwritten signature captured on a tablet, PNG data URL. Optional.</summary>
    public string? SignatureDataUrl { get; set; }

    /// <summary>31.12. of the year in which the 10-year period ends (§ 3 Abs. 2 Satz 4 NiSV).</summary>
    public DateOnly DeleteAfter { get; set; }

    public DateTime? VoidedAt { get; set; }
    public string? VoidReason { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Guid? CreatedByUserId { get; set; }

    public Customer Customer { get; set; } = null!;
}

/// <summary>Behandlungsprotokoll for one session (best practice; not explicitly required by the NiSV).</summary>
public class NisvTreatmentRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid CustomerId { get; set; }
    public NisvTechnology Technology { get; set; }
    public Guid? ConsultationId { get; set; }

    public string CustomerName { get; set; } = string.Empty;
    public Guid? BookingId { get; set; }
    public Guid? ServiceId { get; set; }
    public string? ServiceName { get; set; }
    public Guid? EmployeeId { get; set; }
    public string OperatorName { get; set; } = string.Empty;
    public Guid? DeviceId { get; set; }
    public string? DeviceName { get; set; }

    public DateTime TreatedAt { get; set; } = DateTime.UtcNow;
    public string? BodyArea { get; set; }
    /// <summary>Fitzpatrick I–VI, free text so studios can also note e.g. "III, gebräunt".</summary>
    public string? SkinType { get; set; }
    /// <summary>Device parameters, e.g. Wellenlänge, Fluence, Pulsdauer, Spotgröße, Frequenz.</summary>
    public string? Parameters { get; set; }
    /// <summary>§ 3 Abs. 1 Nr. 4: Funktions- und Zustandsprüfung vor der Anwendung durchgeführt.</summary>
    public bool DeviceCheckDone { get; set; }
    public bool ContraindicationsChecked { get; set; }
    public bool TestPatch { get; set; }
    public string? SkinReaction { get; set; }
    public string? Notes { get; set; }

    public DateOnly DeleteAfter { get; set; }

    public DateTime? VoidedAt { get; set; }
    public string? VoidReason { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Guid? CreatedByUserId { get; set; }

    public Customer Customer { get; set; } = null!;
}
