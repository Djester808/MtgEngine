using System.Text;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>File bounds and printing rules common to collection and deck lists.</summary>
internal static class ImportFile
{
    internal const string PrintingUnavailable = "printingUnavailable";

    /// <summary>
    /// One search per card per import. The first failed live call, for a name or for printings, ends the
    /// live calls of that import. The state ends with the request, so the next import asks again.
    /// </summary>
    internal sealed class PrintingSearch(ICardLookup cards)
    {
        private readonly Dictionary<string, PrintingDto[]?> _editions = [];

        /// <summary>A live call of this import failed. The importer sets it for a name.</summary>
        internal bool Failed { get; set; }

        internal async Task<PrintingDto[]?> GetAsync(string oracleId, CancellationToken ct)
        {
            if (!_editions.TryGetValue(oracleId, out var printings))
            {
                printings = Failed
                    ? await cards.GetLocalPrintingsAsync(oracleId, ct).ConfigureAwait(false)
                    : await cards.TryGetPrintingsAsync(oracleId, ct).ConfigureAwait(false);
                Failed |= printings is null;
                _editions.Add(oracleId, printings);
            }
            return printings;
        }
    }

    internal static async Task<string> ReadAsync(Stream? file, long length, CancellationToken ct)
    {
        if (file is null || length == 0)
            throw new InvalidRequestException("Choose a file to import.");
        if (length > CollectionImportLimits.MaxFileBytes)
            throw new ContentTooLargeException("The file is larger than 2 MB. Split it and import each part.");

        using (var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            // The declared length was checked above; the read is capped too, so a body longer than
            // its declared length is refused rather than read whole. A file never decodes to more
            // characters than it has bytes, so the buffer is sized to the body, not to the cap.
            var cap = (int)length;
            var buffer = new char[cap + 1];
            var read = await reader.ReadBlockAsync(buffer, ct).ConfigureAwait(false);
            if (read > cap)
                throw new ContentTooLargeException("The file is larger than 2 MB. Split it and import each part.");
            return new string(buffer, 0, read);
        }
    }

    internal static (CollectionImportFormat Format, List<CsvRecord> Records) ReadCsv(
        string text, string? source, bool deck, CancellationToken ct)
    {
        List<CsvRecord> records;
        using (var reader = new StringReader(text))
            records = CsvFile.Read(reader, CollectionImportLimits.MaxRows + 1, ct);
        if (records.Count == 0 || records[0].Error is not null)
            throw new InvalidRequestException("The file has no header row.");
        var format = CollectionImportFormat.For(records[0].Fields, source, deck);
        return (format, records);
    }

    // One CSV row read through its source's columns: its cells, or why it cannot be imported.
    internal static (int Line, CollectionImportCells? Cells, string? Error, string Name, bool FinishGiven) ReadRow(
        CollectionImportFormat format, CsvRecord record, bool deck)
    {
        if (record.Error is not null)
            return (record.Line, null, record.Error, "", true);
        if (record.Fields.Length != format.Width)
            return (record.Line, null, $"The row has {record.Fields.Length} columns; the header has {format.Width}.", "", true);
        var cells = format.Read(record.Fields, out var error, deck);
        return (record.Line, cells, error, cells is null ? format.Name(record.Fields) : "", format.HasFinishColumn);
    }

    internal static void CheckRows(int count)
    {
        if (count > CollectionImportLimits.MaxRows)
            throw new InvalidRequestException("A file can have at most 5,000 card rows. Split it and import each part.");
    }

    internal static (PrintingDto[] InSet, PrintingDto[] Exact) Match(CollectionImportCells cells, PrintingDto[] printings)
    {
        var inSet = cells.SetCode is { } code
            ? printings.Where(p => string.Equals(p.SetCode, code, StringComparison.OrdinalIgnoreCase)).ToArray()
            : cells.SetName is { } setName
                ? printings.Where(p => string.Equals(p.SetName, setName, StringComparison.OrdinalIgnoreCase)).ToArray()
                : printings;
        var exact = cells.CollectorNumber is { } number
            ? inSet.Where(p => string.Equals(p.CollectorNumber, number, StringComparison.OrdinalIgnoreCase)).ToArray()
            : inSet;
        return (inSet, exact);
    }

    // Only an omitted finish follows the collection order (nonfoil, foil, etched): the first one
    // any of the printings has. With none, keep the parser's default so an empty list still fails.
    internal static string FinishAmong(CollectionImportCells cells, bool finishGiven, params IReadOnlyList<string>?[] offered) =>
        finishGiven
            ? cells.Finish
            : CollectionFinishData.Finishes.FirstOrDefault(f => offered.Any(o => CollectionService.PrintingFinishError(o, f) is null)) ?? cells.Finish;
}
