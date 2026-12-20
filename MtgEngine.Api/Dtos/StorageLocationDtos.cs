using System.ComponentModel.DataAnnotations;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Dtos;

/// <summary>Create or rename a storage location (#122).</summary>
public sealed record StorageLocationRequest(
    [Required, StringLength(StorageLocation.NameMaxLength, MinimumLength = 1)] string Name);

public sealed record StorageLocationDto(Guid Id, string Name);

/// <summary>How many cards (every finish) a location holds, so a delete can say how many lose it (#440).</summary>
public sealed record StorageLocationUsageDto(int Cards);

/// <summary>The location a create asked for, and whether this call made it (false when the
/// name already existed, so a retried create returns the same location).</summary>
public sealed record StorageLocationCreated(StorageLocationDto Location, bool Created);
