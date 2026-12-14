using System.Globalization;

namespace MtgEngine.Api.Services;

/// <summary>
/// One CSV field for every export the API writes (collections and decks): always quoted, with
/// quotes doubled (RFC 4180 section 2), and spreadsheet formulas neutralised.
/// </summary>
public static class CsvCell
{
    public static string Format(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        // Quoting alone does not stop spreadsheet formula execution.
        var start = text.TrimStart();
        if (start.StartsWith('=') || start.StartsWith('+') || start.StartsWith('-') || start.StartsWith('@'))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
