using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace ScanServerSpike;

// ---- The proposed request and answer ----------------------------------

public sealed record ScanBatchLine(
    Guid LineId,
    [CardId] string ScryfallId,
    [Required, StringLength(8, MinimumLength = 2)] string Language,
    [Required, AllowedValues("nonfoil", "foil", "etched")] string Finish,
    [Range(1, 99)] int Quantity,
    [AllowedValues(null, "NM", "LP", "MP", "HP", "DMG")] string? Condition = null,
    [StringLength(64)] string? Location = null);

public sealed record ScanBatchRequest(Guid BatchId, [Required, MinLength(1), MaxLength(500)] ScanBatchLine[] Lines);

/// <summary>A line that was not filed: it stays in the session.</summary>
public sealed record RefusedScanLine(Guid LineId, string Reason);

/// <summary>A detail the line stated that was not written, because the row already holds other copies.</summary>
public sealed record KeptScanDetail(Guid LineId, string Field);

public sealed record ScanBatchResult(int Copies, int Created, int Updated, RefusedScanLine[] Refused, KeptScanDetail[] Kept)
{
    public Guid? UndoToken { get; init; }
    public bool Replayed { get; init; }
}

[ApiController, Authorize, Route("api/spike/collections/{collectionId:guid}/scan-batches")]
public sealed class ScanBatchController(ScanBatchPrototype batches) : ControllerBase
{
    [HttpPost]
    public Task<ScanBatchResult> File(Guid collectionId, ScanBatchRequest request, CancellationToken ct) =>
        batches.FileAsync(collectionId, User.FindFirstValue(ClaimTypes.NameIdentifier)!, request, ct);
}

/// <summary>
/// "Add these copies" on top of the import path: its plan, its one save, its Undo, unchanged. What is
/// new is the receipt, the split into filed and refused lines, and turning "add N" into "set to
/// held + N" inside the import's own transaction.
/// </summary>
public sealed class ScanBatchPrototype(MtgEngineDbContext db, ICardLookup cards, CollectionImportService importer, CollectionMutationUndoService undo)
{
    // A spike makes no migration, so its table is made by hand in its own throw-away database.
    public const string CreateReceipts = """
        CREATE TABLE IF NOT EXISTS SpikeScanReceipts (
            UserId TEXT NOT NULL, BatchId TEXT NOT NULL, Hash TEXT NOT NULL, Result TEXT NOT NULL,
            CreatedAt TEXT NOT NULL, PRIMARY KEY (UserId, BatchId)) WITHOUT ROWID
        """;

    private sealed record Receipt(string Hash, string Result);

    /// <summary>Leaves the import's transaction without a write when the batch turns out to be filed already.</summary>
    private sealed class AlreadyFiledException : Exception;

    public async Task<ScanBatchResult> FileAsync(Guid collectionId, string owner, ScanBatchRequest request, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { collectionId, request })));
        if (await ReplayAsync(owner, request.BatchId, hash, ct) is { } earlier)
            return earlier;

        // 1. Sort out the lines the catalogue refuses, each with its reason.
        var refused = new List<RefusedScanLine>();
        var good = new List<(ScanBatchLine Line, string Oracle)>();
        foreach (var line in request.Lines)
        {
            var card = await cards.GetLocalByScryfallIdAsync(line.ScryfallId, ct);
            if (card is null)
                refused.Add(new(line.LineId, "unknownPrinting"));
            else if (card.Finishes?.Contains(line.Finish) == false)
                refused.Add(new(line.LineId, "finish"));
            else
                good.Add((line, card.OracleId));
        }
        if (good.Count == 0)
            return new(0, 0, 0, [.. refused], []);

        // 2. The import's own plan, over the good lines.
        var plan = await importer.PlanAsync(collectionId, owner, new CollectionImportRequest([.. good.Select(g =>
            new CollectionImportLine(g.Line.ScryfallId, g.Line.Language, g.Line.Finish, g.Line.Quantity, g.Line.Condition, Location: g.Line.Location))]), ct);

        // 3. The import's own transaction, save and Undo.
        try
        {
            var change = await undo.RunImportAsync(owner, collectionId, plan.OracleIds, async () =>
            {
                // The write lock is held from here, so a second copy of this request waits and then sees the receipt.
                if (await ReceiptAsync(owner, request.BatchId, ct) is not null)
                    throw new AlreadyFiledException();
                var kept = await RaiseAsync(plan, [.. good.Select(g => g.Line)], ct);
                var filed = await importer.ApplyAsync(plan, owner, ct);
                var result = new ScanBatchResult(good.Sum(g => g.Line.Quantity), filed.Created, filed.Updated, [.. refused], kept);
                await db.Database.ExecuteSqlAsync($"INSERT INTO SpikeScanReceipts VALUES ({owner}, {request.BatchId.ToString()}, {hash}, {JsonSerializer.Serialize(result)}, {DateTime.UtcNow})", ct);
                return result;
            }, ct);
            // The product writes the token with the receipt, in the transaction. RecordAsync makes the
            // token after this callback, so that needs a small change there (see the report).
            var answer = change.Value with { UndoToken = change.Token };
            await db.Database.ExecuteSqlAsync($"UPDATE SpikeScanReceipts SET Result = {JsonSerializer.Serialize(answer)} WHERE UserId = {owner} AND BatchId = {request.BatchId.ToString()}", ct);
            return answer;
        }
        catch (AlreadyFiledException)
        {
            return (await ReplayAsync(owner, request.BatchId, hash, ct))!;
        }
    }

    private async Task<Receipt?> ReceiptAsync(string owner, Guid batch, CancellationToken ct) =>
        (await db.Database.SqlQuery<Receipt>($"SELECT Hash, Result FROM SpikeScanReceipts WHERE UserId = {owner} AND BatchId = {batch.ToString()}").ToListAsync(ct)).SingleOrDefault();

    private async Task<ScanBatchResult?> ReplayAsync(string owner, Guid batch, string hash, CancellationToken ct)
    {
        if (await ReceiptAsync(owner, batch, ct) is not { } receipt)
            return null;
        if (receipt.Hash != hash)
            throw new InvalidResourceStateException("This batch was already filed with other cards.");
        return JsonSerializer.Deserialize<ScanBatchResult>(receipt.Result)! with { Replayed = true };
    }

    /// <summary>
    /// Turns the plan's "N copies" into "held + N", because ApplyAsync sets counts. Runs under the
    /// write lock. Also pins a row without a printing, as the single add does, and never lets one
    /// scanned copy rewrite the condition or place of the copies already in the row.
    /// </summary>
    private async Task<KeptScanDetail[]> RaiseAsync(CollectionImportService.Plan plan, ScanBatchLine[] lines, CancellationToken ct)
    {
        var oracles = plan.OracleIds;
        var rows = await db.CollectionCards.Where(c => c.CollectionId == plan.CollectionId && oracles.Contains(c.OracleId)).ToListAsync(ct);
        var byKey = rows.Where(r => r.ScryfallId is not null).ToDictionary(r => (r.ScryfallId!, r.Language, r.Board));
        var unpinned = rows.Where(r => r.ScryfallId is null).ToLookup(r => (r.OracleId, r.Language, r.Board));
        var places = await db.StorageLocations.AsNoTracking().Where(l => l.UserId == db.Collections.First(c => c.Id == plan.CollectionId).UserId)
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var byGroup = lines.ToLookup(l => (MtgEngine.Domain.ValueObjects.CardId.Normalize(l.ScryfallId)!, l.Language, l.Finish));
        var kept = new List<KeptScanDetail>();
        foreach (var group in plan.Groups)
        {
            if (!byKey.TryGetValue((group.ScryfallId, group.Language, group.Board), out var row))
            {
                row = unpinned[(group.Card.OracleId, group.Language, group.Board)].FirstOrDefault(r => r.ScryfallId is null);
                if (row is not null)
                    row.ScryfallId = group.ScryfallId;
            }
            foreach (var (finish, added) in group.Finishes.ToArray())
            {
                var held = row is null ? 0 : CollectionFinishData.Quantity(row, finish);
                var condition = held > 0 ? CollectionFinishData.Read(row!, finish).Condition : added.Condition;
                kept.AddRange(byGroup[(group.ScryfallId, group.Language, finish)]
                    .Where(l => l.Condition is not null && l.Condition != condition).Select(l => new KeptScanDetail(l.LineId, "condition")));
                group.Finishes[finish] = added with { Quantity = held + added.Quantity, Condition = held > 0 ? null : added.Condition };
            }
            if (row?.StorageLocationId is { } place && group.Location is { } stated && !string.Equals(places.GetValueOrDefault(place), stated, StringComparison.OrdinalIgnoreCase))
            {
                kept.AddRange(lines.Where(l => l.ScryfallId == group.ScryfallId && l.Location is not null).Select(l => new KeptScanDetail(l.LineId, "location")));
                group.Location = null;
            }
        }
        await db.SaveChangesAsync(ct);
        return [.. kept];
    }
}
