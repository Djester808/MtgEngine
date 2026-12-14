using System.Text;

namespace MtgEngine.Api.Services;

/// <summary>One CSV record: its fields, and the file line it starts on (1-based) for error reports.</summary>
/// <param name="Error">Set when the record could not be read whole, such as a quote that never closes.</param>
public sealed record CsvRecord(int Line, string[] Fields, string? Error = null);

/// <summary>
/// Reads RFC 4180 CSV: fields in double quotes may hold commas, line breaks and doubled quotes;
/// records end at CRLF, LF or CR. Blank lines are skipped. A byte order mark is the reader's
/// business (<see cref="StreamReader"/> drops it), and so is the encoding.
/// </summary>
/// <remarks>
/// The reader never throws on bad input. A quote that is never closed makes the rest of the file
/// one record with <see cref="CsvRecord.Error"/> set, so the caller can report that row and keep
/// the ones before it. The text after a closing quote, up to the next comma, joins the field
/// (<c>"a"b</c> reads <c>ab</c>), as spreadsheets do.
/// </remarks>
public static class CsvFile
{
    /// <summary>Reads records until the input ends or <paramref name="maxRecords"/> is passed.</summary>
    /// <returns>At most <paramref name="maxRecords"/> + 1 records, so the caller can tell the cap was passed.</returns>
    public static List<CsvRecord> Read(TextReader reader, int maxRecords, CancellationToken ct)
    {
        var records = new List<CsvRecord>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var line = 1;
        var start = 1;
        var quoted = false;
        var any = false;

        void EndField()
        {
            fields.Add(field.ToString());
            field.Clear();
        }

        bool EndRecord()
        {
            EndField();
            // A line with nothing on it is not a record.
            if (any || fields.Count > 1 || fields[0].Length > 0)
                records.Add(new CsvRecord(start, [.. fields]));
            fields.Clear();
            any = false;
            ct.ThrowIfCancellationRequested();
            return records.Count > maxRecords;
        }

        int c;
        while ((c = reader.Read()) >= 0)
        {
            var ch = (char)c;
            if (quoted)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        field.Append('"');
                    }
                    else
                        quoted = false;
                }
                else
                {
                    if (ch == '\n' || (ch == '\r' && reader.Peek() != '\n'))
                        line++;
                    field.Append(ch);
                }
                continue;
            }
            switch (ch)
            {
                case '"':
                    quoted = true;
                    any = true;
                    break;
                case ',':
                    EndField();
                    any = true;
                    break;
                case '\r':
                    if (reader.Peek() == '\n')
                        reader.Read();
                    if (EndRecord())
                        return records;
                    start = ++line;
                    break;
                case '\n':
                    if (EndRecord())
                        return records;
                    start = ++line;
                    break;
                default:
                    field.Append(ch);
                    break;
            }
        }
        if (quoted)
        {
            records.Add(new CsvRecord(start, [], "A quoted field is never closed."));
            return records;
        }
        EndRecord();
        return records;
    }
}
