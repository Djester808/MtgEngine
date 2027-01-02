using Microsoft.Data.Sqlite;

namespace MtgEngine.Api.Services;

/// <summary>
/// Where the app keeps its files (#60): the database, and the folders of downloaded card data and
/// prices. <c>Data:Directory</c> moves all of them at once; each also has a setting of its own,
/// which wins. Blank counts as not set.
/// </summary>
/// <remarks>
/// A bad setting stops the app at boot, before anything is opened: the alternative is a new, empty
/// database in a place nobody chose. No message carries the connection string, which may hold a
/// password.
/// </remarks>
internal static class DataLocations
{
    public const string DirectoryPath = "Data:Directory";
    public const string ConnectionStringPath = "ConnectionStrings:Default";

    private const string DatabaseFileName = "mtgengine.db";

    public static string BulkData(IConfiguration config) => Folder(config, "BulkData:Directory", "bulk-data");

    public static string CardCache(IConfiguration config) => Folder(config, "ScryfallCache:Directory", "card-cache");

    public static string PriceHistory(IConfiguration config) => Folder(config, "PriceBackfill:Directory", "price-history");

    /// <summary>The database: its own setting, else a file in the data folder, else one in the start folder.</summary>
    public static string ConnectionString(IConfiguration config)
    {
        if (Setting(config, ConnectionStringPath) is { } configured)
        {
            CheckConnectionString(configured);
            return configured;
        }
        return Setting(config, DirectoryPath) is { } data
            ? new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, DatabaseFileName) }.ConnectionString
            : $"Data Source={DatabaseFileName}";
    }

    /// <summary>The full path of the database file, the only part of a connection string fit for a log.</summary>
    public static string DatabaseFile(string connectionString) =>
        Path.GetFullPath(new SqliteConnectionStringBuilder(connectionString).DataSource);

    /// <summary>One folder: its own setting, else <paramref name="name"/> in the data folder, else beside the app.</summary>
    public static string Folder(IConfiguration config, string key, string name) =>
        Setting(config, key) ?? Path.Combine(Setting(config, DirectoryPath) ?? AppContext.BaseDirectory, name);

    /// <summary>Creates the data folder when it is set, and proves that the app can write there.</summary>
    public static void PrepareDirectory(IConfiguration config)
    {
        if (Setting(config, DirectoryPath) is not { } data)
            return;
        if (!Path.IsPathFullyQualified(data))
            throw new ConfigurationException($"{DirectoryPath} must be a full path, such as /data.");

        try
        {
            Directory.CreateDirectory(data);
            var probe = Path.Combine(data, Path.GetRandomFileName());
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException($"{DirectoryPath} cannot be created or written to.");
        }
    }

    private static void CheckConnectionString(string value)
    {
        SqliteConnectionStringBuilder parsed;
        string file;
        try
        {
            parsed = new SqliteConnectionStringBuilder(value);
            file = Path.GetFullPath(parsed.DataSource);
        }
        // What the builder throws for an unknown keyword or a value of the wrong kind, and
        // GetFullPath for an empty path.
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            throw NotAConnectionString();
        }

        // SQLite's own URI form can ask for memory as well.
        var isUri = parsed.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        if (parsed.Mode == SqliteOpenMode.Memory || parsed.DataSource == ":memory:"
            || (isUri && (parsed.DataSource.Contains(":memory:", StringComparison.Ordinal)
                || parsed.DataSource.Contains("mode=memory", StringComparison.Ordinal))))
        {
            throw new ConfigurationException($"{ConnectionStringPath} must name a database file, not an in-memory database.");
        }
        // Any other URI would be taken for a relative path by the folder check and the log.
        if (isUri || string.IsNullOrWhiteSpace(parsed.DataSource))
            throw NotAConnectionString();
        if (!Directory.Exists(Path.GetDirectoryName(file)))
            throw new ConfigurationException($"The folder of the database in {ConnectionStringPath} does not exist.");
    }

    private static ConfigurationException NotAConnectionString() =>
        new($"{ConnectionStringPath} must be a SQLite connection string such as 'Data Source=/data/{DatabaseFileName}'.");

    private static string? Setting(IConfiguration config, string key) =>
        string.IsNullOrWhiteSpace(config[key]) ? null : config[key];
}
