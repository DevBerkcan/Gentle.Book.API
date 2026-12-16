namespace GentleBook.Api.Data.Entities;

/// <summary>
/// Raum / Liege / Gerät (Massage, Beauty, Physio — IndustryFeatures.Resources): a service can need
/// one of several resources (Service.ResourceIds); a slot is only free when one of them is free,
/// and the booking gets it assigned (Booking.ResourceId). See ResourceRules.
/// </summary>
public class Resource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public int DisplayOrder { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
