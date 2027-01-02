using Microsoft.Extensions.Configuration;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Where the database and the downloaded files go (#60): which setting wins, what stays as it was
/// with none, and which settings stop the app.
/// </summary>
public sealed class DataLocationsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mtg-data-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static IConfiguration Config(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, s.Value)))
            .Build();

    private static string Refusal(Action read) => Assert.Throws<ConfigurationException>(read).Message;

    private string RefusedConnection(string value) =>
        Refusal(() => DataLocations.ConnectionString(Config(("ConnectionStrings:Default", value), ("Data:Directory", _dir))));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", "  ")]
    public void With_nothing_set_the_database_is_in_the_start_folder(string? connection, string? data) =>
        Assert.Equal("Data Source=mtgengine.db",
            DataLocations.ConnectionString(Config(("ConnectionStrings:Default", connection), ("Data:Directory", data))));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void The_data_folder_holds_the_database(string? connection) =>
        Assert.Equal($"Data Source={Path.Combine(_dir, "mtgengine.db")}",
            DataLocations.ConnectionString(Config(("ConnectionStrings:Default", connection), ("Data:Directory", _dir))));

    [Fact]
    public void The_connection_string_wins_over_the_data_folder_and_is_used_as_written()
    {
        var own = $"Data Source={Path.Combine(_dir, "own.db")};Pooling=False";

        Assert.Equal(own, DataLocations.ConnectionString(Config(("ConnectionStrings:Default", own), ("Data:Directory", "/elsewhere"))));
    }

    [Fact]
    public void A_relative_database_path_is_in_the_start_folder()
    {
        Assert.Equal("Data Source=own.db", DataLocations.ConnectionString(Config(("ConnectionStrings:Default", "Data Source=own.db"))));
        Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), "own.db"), DataLocations.DatabaseFile("Data Source=own.db;Pooling=False"));
    }

    [Theory]
    [InlineData("BulkData:Directory", "bulk-data")]
    [InlineData("ScryfallCache:Directory", "card-cache")]
    [InlineData("PriceBackfill:Directory", "price-history")]
    public void A_folder_is_its_own_setting_then_the_data_folder_then_beside_the_app(string key, string name)
    {
        string Read(string? own, string? data)
        {
            var config = Config((key, own), ("Data:Directory", data));
            return name switch
            {
                "bulk-data" => DataLocations.BulkData(config),
                "card-cache" => DataLocations.CardCache(config),
                _ => DataLocations.PriceHistory(config),
            };
        }

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, name), Read(null, null));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, name), Read("", " "));
        Assert.Equal(Path.Combine(_dir, name), Read(null, _dir));
        Assert.Equal(Path.Combine(_dir, name), Read(" ", _dir));
        Assert.Equal("/own", Read("/own", _dir));
        Assert.Equal("/own", Read("/own", null));
    }

    [Theory]
    [InlineData("mtgengine.db")]
    [InlineData("Host=localhost;Port=5432;Password=secret")]
    [InlineData("Data Source=x.db;Mode=Sideways;Password=secret")]
    [InlineData("Data Source=x.db;Pooling=maybe;Password=secret")]
    [InlineData("Data Source=x.db;Default Timeout=99999999999;Password=secret")]
    [InlineData("Password=secret")]
    [InlineData("Data Source=;Password=secret")]
    [InlineData("Data Source=\"  \";Password=secret")]
    [InlineData("Data Source=file:/data/mtgengine.db;Password=secret")]
    public void What_is_no_sqlite_connection_string_is_refused_without_repeating_it(string value) =>
        Assert.Equal("ConnectionStrings:Default must be a SQLite connection string such as 'Data Source=/data/mtgengine.db'.", RefusedConnection(value));

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=cards;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=file::memory:")]
    [InlineData("Data Source=\"FILE:cards?mode=memory\"")]
    public void A_database_in_memory_is_refused(string value) =>
        Assert.Equal("ConnectionStrings:Default must name a database file, not an in-memory database.", RefusedConnection(value));

    [Fact]
    public void A_file_may_have_memory_in_its_name()
    {
        var own = $"Data Source={Path.Combine(_dir, "mode=memory.db")}";

        Assert.Equal(own, DataLocations.ConnectionString(Config(("ConnectionStrings:Default", own))));
    }

    [Fact]
    public void A_database_in_a_missing_folder_is_refused() =>
        Assert.Equal("The folder of the database in ConnectionStrings:Default does not exist.",
            RefusedConnection($"Data Source={Path.Combine(_dir, "missing", "own.db")};Password=secret"));

    [Theory]
    [InlineData("data")]
    [InlineData("./data")]
    public void A_data_folder_that_is_no_full_path_is_refused(string value) =>
        Assert.Equal("Data:Directory must be a full path, such as /data.",
            Refusal(() => DataLocations.PrepareDirectory(Config(("Data:Directory", value)))));

    [Fact]
    public void A_file_in_the_place_of_the_data_folder_is_refused()
    {
        var file = Path.Combine(_dir, "file");
        File.WriteAllText(file, "");

        Assert.Equal("Data:Directory cannot be created or written to.",
            Refusal(() => DataLocations.PrepareDirectory(Config(("Data:Directory", file)))));
    }

    [Fact]
    public void A_missing_data_folder_is_created_and_the_probe_is_gone()
    {
        var data = Path.Combine(_dir, "a", "b");

        DataLocations.PrepareDirectory(Config(("Data:Directory", data)));

        Assert.True(Directory.Exists(data));
        Assert.Empty(Directory.EnumerateFileSystemEntries(data));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void No_data_folder_is_nothing_to_prepare(string? value) =>
        Assert.Null(Record.Exception(() => DataLocations.PrepareDirectory(Config(("Data:Directory", value)))));
}
