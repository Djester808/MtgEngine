namespace MtgEngine.Api.Dtos;

public sealed record CollectionVisibilityRequest(bool Public);
public sealed record CollectionCountBucket(string Key, int Copies);
/// <summary>Public-safe counts only: no card names, notes, tags, purchase details, or monetary values.</summary>
/// <summary>A shared trade list (#119): names and counts only. Counts are public, money is not.</summary>
public sealed record PublicTradeList(string Username, PublicTradeCard[] Cards, int Total);
public sealed record PublicTradeCard(string OracleId, string Name, int Count);
public sealed record PublicCollectionSummary(int Copies, int UniquePrintings, int UniqueCards,
    CollectionCountBucket[] ByColor, CollectionCountBucket[] ByType, CollectionCountBucket[] ByRarity,
    CollectionCountBucket[] BySet, CollectionCountBucket[] ByFinish, CollectionCountBucket[] Curve);
