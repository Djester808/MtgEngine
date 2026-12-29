using System.Text.Json;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;
namespace MtgEngine.Api.Services;

public static class CollectionFinishData
{
    public static readonly string[] Finishes = ["nonfoil", "foil", "etched"];
    public static decimal? PriceUsd(CardPricesDto? prices, string finish) => finish switch
    {
        "foil" => prices?.UsdFoil,
        "etched" => prices?.UsdEtched,
        _ => prices?.Usd,
    };

    public static string Normalize(string value)
    {
        var finish = value.Trim().ToLowerInvariant();
        return Finishes.Contains(finish) ? finish : throw new InvalidRequestException("Choose nonfoil, foil or etched.");
    }
    /// <summary>
    /// For an action that works on whole rows: a <c>finish</c> sent to it is refused, since ignoring
    /// it would change copies the caller meant to leave (#1077). An unknown value is told so first.
    /// </summary>
    public static void RefuseFinish(string? finish)
    {
        if (finish is null)
            return;
        Normalize(finish);
        throw new InvalidRequestException("A finish can be chosen only for a collection bulk remove.");
    }
    public static Dictionary<string, CollectionFinishMetadata> All(CollectionCard row)
    {
        try
        { return (JsonSerializer.Deserialize<Dictionary<string, CollectionFinishMetadata>>(row.FinishMetadataJson) ?? []).Where(p => Finishes.Contains(p.Key) && p.Value is not null).ToDictionary(p => p.Key, p => p.Value); }
        catch (JsonException) { return []; }
    }
    public static int Quantity(CollectionCard row, string finish) => finish switch { "foil" => row.QuantityFoil, "etched" => row.QuantityEtched, _ => row.Quantity };
    public static void SetQuantity(CollectionCard row, string finish, int quantity)
    {
        if (finish == "foil")
            row.QuantityFoil = quantity;
        else if (finish == "etched")
            row.QuantityEtched = quantity;
        else
            row.Quantity = quantity;
    }
    public static CollectionFinishMetadata Read(CollectionCard row, string finish, Dictionary<string, CollectionFinishMetadata>? values = null)
    {
        values ??= All(row);
        return values.TryGetValue(finish, out var stored) ? stored : new(row.Condition, row.PurchasePrice, row.PurchaseCurrency,
            CollectionMetadataService.Tags(row.TagsJson), row.AddedAt,
            finish switch { "foil" => row.PriceUsdFoilAtAdd, "etched" => row.PriceUsdEtchedAtAdd, _ => row.PriceUsdAtAdd });
    }
    public static void Write(CollectionCard row, string finish, CollectionFinishMetadata value)
    {
        var values = All(row);
        values[finish] = value;
        row.FinishMetadataJson = JsonSerializer.Serialize(values);
    }
    /// <summary>
    /// Dates the finishes a row gains, which start from the row's own tags. Returns a new finish
    /// that would start with more than 20 (#1057), and the caller then refuses the whole request;
    /// a finish in <paramref name="retagged"/> gets its tags from the caller and is not checked, and
    /// with <paramref name="keepAll"/> (a deck) none is.
    /// </summary>
    public static string? Initialize(CollectionCard row, int normalAdded, int foilAdded, int etchedAdded, CardDefinition? card, DateTime now,
        IReadOnlyCollection<string>? retagged = null, bool keepAll = false)
    {
        var values = All(row);
        var changed = false;
        foreach (var (finish, added) in new[] { ("nonfoil", normalAdded), ("foil", foilAdded), ("etched", etchedAdded) })
        {
            if (added <= 0 || Quantity(row, finish) != added)
                continue;
            var previous = Read(row, finish, values);
            if (!keepAll && InheritsTooMany(row, finish, retagged?.Contains(finish) == true))
                return finish;
            values[finish] = previous with { AddedAt = now, PriceAtAdd = finish switch { "foil" => card?.Prices.UsdFoil, "etched" => card?.Prices.UsdEtched, _ => card?.Prices.Usd } };
            changed = true;
        }
        if (changed)
            row.FinishMetadataJson = JsonSerializer.Serialize(values);
        return null;
    }
    /// <summary>
    /// Whether a finish the row does not hold yet would start with more than 20 tags. A finish that
    /// is <paramref name="retagged"/> takes the caller's tags instead of the row's. The add, the
    /// edit, the import commit and its preview all ask here.
    /// </summary>
    public static bool InheritsTooMany(CollectionCard row, string finish, bool retagged) =>
        !retagged && Read(row, finish).Tags is { Length: > 20 };
    public static void ClearEmpty(CollectionCard row)
    {
        var values = All(row);
        foreach (var finish in Finishes.Where(f => Quantity(row, f) == 0))
            values.Remove(finish);
        row.FinishMetadataJson = JsonSerializer.Serialize(values);
    }
    public static void PreserveOwned(CollectionCard row)
    {
        var values = All(row);
        foreach (var finish in Finishes.Where(f => Quantity(row, f) > 0))
            values[finish] = Read(row, finish, values);
        row.FinishMetadataJson = JsonSerializer.Serialize(values);
    }
    /// <summary>
    /// The tags of two lists of one finish (#992), by the language migration's rule: trimmed, no
    /// blanks, one of each ignoring case (the first list's spelling), sorted. Null when the join
    /// would add to the first list and pass 20; a list already past 20 that gains nothing stays.
    /// </summary>
    public static string[]? JoinTags(string[]? held, string[]? added)
    {
        var kept = Clean(held ?? []);
        var joined = Clean(kept.Concat(added ?? []));
        return joined.Length > 20 && kept.Length > 0 && joined.Length > kept.Length ? null : joined;

        static string[] Clean(IEnumerable<string> tags) =>
            [.. tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Gives the target the details of the copies it takes. A finish it already owns keeps its own
    /// details and gains the source's tags; returns that finish when the joined tags do not fit,
    /// and the caller then refuses the whole request. With <paramref name="keepAll"/> every tag is
    /// kept, however many (#1057).
    /// </summary>
    public static string? CopyInto(CollectionCard source, CollectionCard target, int normal, int foil, int etched, bool keepAll)
    {
        PreserveOwned(target);
        var values = All(target);
        var sourceValues = All(source);
        foreach (var (finish, moved) in new[] { ("nonfoil", normal), ("foil", foil), ("etched", etched) })
        {
            if (moved <= 0)
                continue;
            var incoming = Read(source, finish, sourceValues);
            if (Quantity(target, finish) == 0)
                values[finish] = incoming;
            // With nothing held, the join has no list to push past 20, so it keeps both whole.
            else if (JoinTags(keepAll ? null : values[finish].Tags,
                keepAll ? [.. values[finish].Tags ?? [], .. incoming.Tags ?? []] : incoming.Tags) is { } tags)
                values[finish] = values[finish] with { Tags = tags };
            else
                return finish;
        }

        target.FinishMetadataJson = JsonSerializer.Serialize(values);
        return null;
    }
    public static string Subset(CollectionCard source, int normal, int foil, int etched)
    {
        var values = All(source);
        return JsonSerializer.Serialize(new[] { ("nonfoil", normal), ("foil", foil), ("etched", etched) }.Where(p => p.Item2 > 0).ToDictionary(p => p.Item1, p => Read(source, p.Item1, values)));
    }
    public static Dictionary<string, CollectionFinishSummary> Summaries(CollectionCard row)
    {
        var values = All(row);
        return Finishes.Where(f => Quantity(row, f) > 0).ToDictionary(f => f, f => { var value = Read(row, f, values); return new CollectionFinishSummary(value.Condition, value.Tags ?? [], value.AddedAt, value.PriceAtAdd); });
    }
    public static void ApplyLegacy(CollectionCard row)
    {
        var values = All(row);
        foreach (var finish in Finishes.Where(f => Quantity(row, f) > 0))
        {
            var previous = Read(row, finish, values);
            values[finish] = previous with { Condition = row.Condition, PurchasePrice = row.PurchasePrice, Currency = row.PurchaseCurrency, Tags = CollectionMetadataService.Tags(row.TagsJson) };
        }
        row.FinishMetadataJson = JsonSerializer.Serialize(values);
    }
    /// <summary>
    /// One bulk edit of every owned finish. Returns the finish a new tag does not fit, and the
    /// caller then refuses the whole request; a step that adds no tag is never refused (#1057).
    /// </summary>
    public static string? Bulk(CollectionCard row, string action, string? tag, string? condition)
    {
        var values = All(row);
        foreach (var finish in Finishes.Where(f => Quantity(row, f) > 0))
        {
            var value = Read(row, finish, values);
            if (action == "tag")
            {
                if (JoinTags(value.Tags, [tag!]) is not { } tags)
                    return finish;
                values[finish] = value with { Tags = tags };
            }
            else
                values[finish] = action switch { "condition" => value with { Condition = condition }, "untag" => value with { Tags = [.. (value.Tags ?? []).Where(t => !string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))] }, _ => value };
        }
        row.FinishMetadataJson = JsonSerializer.Serialize(values);
        return null;
    }
}
