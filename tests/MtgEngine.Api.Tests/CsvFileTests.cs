using System.Text;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>The CSV reader behind collection import (#116): RFC 4180 fields, line ends and bad input.</summary>
public sealed class CsvFileTests
{
    private static List<CsvRecord> Read(string text, int max = 100) => CsvFile.Read(new StringReader(text), max, CancellationToken.None);

    [Fact]
    public void Quoted_fields_keep_commas_doubled_quotes_and_line_breaks()
    {
        var records = Read("Name,Tags\r\n\"Chatterfang, Squirrel General\",\"say \"\"hi\"\"\r\nsecond line\"\r\nNext,x\r\n");

        Assert.Equal(["Name", "Tags"], records[0].Fields);
        Assert.Equal(["Chatterfang, Squirrel General", "say \"hi\"\r\nsecond line"], records[1].Fields);
        Assert.Equal(["Next", "x"], records[2].Fields);
        Assert.Equal(3, records.Count);
    }

    [Fact]
    public void Each_record_reports_the_line_it_starts_on_past_multi_line_fields()
    {
        var records = Read("h1,h2\n\"a\nb\nc\",1\n\nlast,2\rcr,3");

        Assert.Equal([1, 2, 6, 7], records.Select(r => r.Line));
        Assert.Equal(["cr", "3"], records[3].Fields);
    }

    [Fact]
    public void A_crlf_counts_as_one_line_inside_and_outside_quotes()
    {
        var records = Read("h1,h2\r\n\"a\r\nb\",1\r\nlast,2");

        Assert.Equal([1, 2, 4], records.Select(r => r.Line));
    }

    [Fact]
    public void A_line_holding_only_an_empty_quoted_field_is_a_record()
    {
        var records = Read("h\n\"\"\nx");

        Assert.Equal(["h", "", "x"], records.Select(r => Assert.Single(r.Fields)));
    }

    [Fact]
    public void A_nul_character_inside_a_cell_does_not_end_the_file()
    {
        var records = Read("a\0b,c\nd,e");

        Assert.Equal(["a\0b", "c"], records[0].Fields);
        Assert.Equal(2, records.Count);
    }

    [Theory]
    [InlineData("a,b\r\nc,d\r\n")]
    [InlineData("a,b\nc,d\n")]
    [InlineData("a,b\rc,d")]
    public void Crlf_lf_and_cr_all_end_a_record(string text)
    {
        var records = Read(text);

        Assert.Equal(2, records.Count);
        Assert.Equal(["c", "d"], records[1].Fields);
    }

    [Fact]
    public void Blank_lines_are_not_records_but_a_row_of_empty_fields_is()
    {
        var records = Read("a,b\n\n\r\n,\n");

        Assert.Equal(2, records.Count);
        Assert.Equal(["", ""], records[1].Fields);
    }

    [Fact]
    public void An_unclosed_quote_becomes_one_error_record_after_the_good_ones()
    {
        var records = Read("a,b\n1,2\n\"never closed,3\n4,5\n");

        Assert.Equal(3, records.Count);
        Assert.Equal(["1", "2"], records[1].Fields);
        Assert.Equal(3, records[2].Line);
        Assert.Equal("A quoted field is never closed.", records[2].Error);
    }

    [Fact]
    public void A_byte_order_mark_does_not_reach_the_first_header()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("Quantity,Name\n1,Sol Ring\n")).ToArray();
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var records = CsvFile.Read(reader, 10, CancellationToken.None);

        Assert.Equal("Quantity", records[0].Fields[0]);
    }

    [Fact]
    public void Reading_stops_one_record_past_the_cap()
    {
        var records = Read(string.Concat(Enumerable.Range(0, 50).Select(i => $"{i}\n")), max: 9);

        Assert.Equal(10, records.Count);
        Assert.Equal("9", records[^1].Fields[0]);
    }

    [Fact]
    public void A_cancelled_read_stops()
    {
        Assert.Throws<OperationCanceledException>(() => CsvFile.Read(new StringReader("a\nb\n"), 10, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Text_after_a_closing_quote_joins_the_field_and_the_last_line_needs_no_line_end()
    {
        var records = Read("\"a\"b,c");

        Assert.Equal(["ab", "c"], Assert.Single(records).Fields);
    }
}
