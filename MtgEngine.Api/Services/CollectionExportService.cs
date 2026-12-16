using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;
namespace MtgEngine.Api.Services;

public sealed record CollectionExport(string Content, string ContentType, string FileName);
public sealed class CollectionExportService(ICollectionReader collections, MtgEngineDbContext db)
{
    public async Task<CollectionExport> ExportAsync(Guid id, string owner, string format, CancellationToken ct)
    {
        if (format is not ("csv" or "text" or CollectionExportPresets.MassEntry) && !CollectionExportPresets.Names.Contains(format))
            throw new InvalidRequestException("Choose CSV, plain text, ManaBox, Moxfield, Archidekt, TCGplayer or TCGplayer Mass Entry.");
        var (collection, metadata, locations) = await LoadAsync(id, owner, ct);
        return Format(collection, metadata, format, locations);
    }

    /// <summary>What each preset changes or leaves out of the owner's collection (#329). A read: nothing is written.</summary>
    public async Task<CollectionExportLimitsDto> LimitsAsync(Guid id, string owner, CancellationToken ct)
    {
        // Every warning reads columns of the row itself, so one query over the rows is enough: no card
        // definition is resolved, and no Scryfall call is made, on a dialog the owner may only look at.
        await using var snapshot = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Collections.AnyAsync(c => c.Id == id && c.UserId == owner && !c.IsDeck, ct))
            throw new ResourceNotFoundException("Collection not found.");
        var rows = await db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == id).ToListAsync(ct);
        var cards = rows.Select(r => new CollectionCardDto { Id = r.Id, OracleId = r.OracleId, ScryfallId = r.ScryfallId, Quantity = r.Quantity, QuantityFoil = r.QuantityFoil, QuantityEtched = r.QuantityEtched });
        return Limits(new CollectionDetailDto { Cards = [.. cards] }, rows.ToDictionary(r => r.Id));
    }

    public static CollectionExportLimitsDto Limits(CollectionDetailDto collection, IReadOnlyDictionary<Guid, CollectionCard> metadata)
    {
        var lines = LimitLines(collection, metadata).ToList();
        return new([.. CollectionExportPresets.Names.Select(preset => CollectionExportPresets.Limits(preset, lines)), CollectionExportPresets.MassEntryLimits(lines)]);
    }

    // One read transaction, so the row metadata matches the quantities the reader returns.
    private async Task<(CollectionDetailDto Collection, Dictionary<Guid, CollectionCard> Metadata, Dictionary<Guid, string> Locations)> LoadAsync(Guid id, string owner, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Collections.AnyAsync(c => c.Id == id && c.UserId == owner && !c.IsDeck, ct))
            throw new ResourceNotFoundException("Collection not found.");
        var collection = await collections.GetCollectionAsync(id, owner, ct)
            ?? throw new ResourceNotFoundException("Collection not found.");
        var metadata = await db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == id).ToDictionaryAsync(c => c.Id, ct);
        var locations = await db.StorageLocations.AsNoTracking().Where(l => l.UserId == owner).ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        return (collection, metadata, locations);
    }
    public static CollectionExport Format(CollectionDetailDto collection, IReadOnlyDictionary<Guid, CollectionCard> metadata, string format,
        IReadOnlyDictionary<Guid, string>? locationNames = null)
    {
        if (CollectionExportPresets.Names.Contains(format))
            return new(CollectionExportPresets.Write(format, LimitLines(collection, metadata).Select(l => l.Line)), "text/csv; charset=utf-8", $"collection-{format}.csv");
        if (format == CollectionExportPresets.MassEntry)
            return new(CollectionExportPresets.WriteMassEntry(LimitLines(collection, metadata).Select(l => l.Line)), "text/plain; charset=utf-8", $"collection-{format}.txt");
        var csv = new StringBuilder("scryfallId,oracleId,unpinned,name,setCode,collectorNumber,quantity,finish,language,board,condition,purchasePriceCents,currency,priceUsdAtAddCents,priceUsdFoilAtAddCents,notes,tags,purchasePrice,priceUsdAtAdd,priceUsdFoilAtAdd,addedAt,priceUsdEtchedAtAdd,priceUsdEtchedAtAddCents,location\r\n");
        var text = new StringBuilder();
        foreach (var card in collection.Cards.OrderBy(c => c.CardDetails?.Name ?? c.OracleId, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id))
        {
            var row = metadata[card.Id];
            foreach (var (quantity, finish) in new[] { (card.Quantity, "nonfoil"), (card.QuantityFoil, "foil"), (card.QuantityEtched, "etched") })
            {
                if (quantity <= 0)
                    continue;
                var name = card.CardDetails?.Name ?? card.OracleId;
                var detail = CollectionFinishData.Read(row, finish);
                var tags = string.Join(";", detail.Tags ?? []);
                var location = row.StorageLocationId is { } locationId ? locationNames?.GetValueOrDefault(locationId) : null;
                var values = new object?[] { card.ScryfallId, card.OracleId, card.ScryfallId is null, name, card.ScryfallId is null ? null : card.CardDetails?.SetCode, card.ScryfallId is null ? null : card.CardDetails?.CollectorNumber, quantity, finish,
                    row.Language, row.Board, detail.Condition, Cents(detail.PurchasePrice), detail.Currency, Cents(card.PriceUsdAtAdd), Cents(card.PriceUsdFoilAtAdd), row.Notes, tags,
                    detail.PurchasePrice, card.PriceUsdAtAdd, card.PriceUsdFoilAtAdd, (detail.AddedAt ?? row.AddedAt).ToString("O", CultureInfo.InvariantCulture), card.PriceUsdEtchedAtAdd, Cents(card.PriceUsdEtchedAtAdd), location };
                csv.AppendLine(string.Join(",", values.Select(CsvCell.Format)));
                text.Append(quantity.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(name.Replace('\r', ' ').Replace('\n', ' '));
                if (finish == "etched")
                    text.Append(" *E*");
                if (finish == "foil")
                    text.Append(" *F*");
                text.Append(" | scryfallId=").Append(card.ScryfallId).Append(" | unpinned=").Append(card.ScryfallId is null)
                    .Append(" | finish=").Append(finish).Append(" | language=").Append(row.Language).Append(" | board=").Append(row.Board)
                    .Append(" | condition=").Append(detail.Condition).Append(" | purchasePriceCents=").Append(Cents(detail.PurchasePrice)?.ToString(CultureInfo.InvariantCulture))
                    .Append(" | currency=").Append(detail.Currency).Append(" | notes=").Append(OneLine(row.Notes)).Append(" | tags=").Append(OneLine(tags)).Append(" | location=").Append(OneLine(location)).AppendLine();
            }
        }
        return format == "text" ? new(text.ToString(), "text/plain; charset=utf-8", "collection.txt")
            : new(csv.ToString(), "text/csv; charset=utf-8", "collection.csv");
    }
    /// <summary>
    /// Every finish of every row with copies, in the order the full export writes them, with the
    /// board and details a preset leaves out.
    /// </summary>
    private static IEnumerable<CollectionExportLimitLine> LimitLines(CollectionDetailDto collection, IReadOnlyDictionary<Guid, CollectionCard> metadata)
    {
        foreach (var card in collection.Cards.OrderBy(c => c.CardDetails?.Name ?? c.OracleId, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id))
        {
            var row = metadata[card.Id];
            var pinned = card.ScryfallId is not null;
            foreach (var (quantity, finish) in new[] { (card.Quantity, "nonfoil"), (card.QuantityFoil, "foil"), (card.QuantityEtched, "etched") })
            {
                if (quantity <= 0)
                    continue;
                var detail = CollectionFinishData.Read(row, finish);
                yield return new(new(card.CardDetails?.Name ?? card.OracleId, pinned ? card.CardDetails?.SetCode : null, pinned ? card.CardDetails?.CollectorNumber : null,
                    card.ScryfallId, quantity, finish, row.Language, detail.Condition), row.Board, row.Notes, detail, row.StorageLocationId is not null);
            }
        }
    }
    private static long? Cents(decimal? amount) => amount.HasValue ? decimal.ToInt64(decimal.Round(amount.Value * 100, 0, MidpointRounding.AwayFromZero)) : null;
    private static string OneLine(string? value) => (value ?? "").Replace('\r', ' ').Replace('\n', ' ');
}
