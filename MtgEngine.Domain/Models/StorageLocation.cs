namespace MtgEngine.Domain.Models;

/// <summary>A box, binder or shelf where a user keeps physical cards (#122). Each user has their own
/// list; a card row names at most one through <see cref="CollectionCard.StorageLocationId"/>.</summary>
public sealed class StorageLocation
{
    public const int NameMaxLength = 64;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
