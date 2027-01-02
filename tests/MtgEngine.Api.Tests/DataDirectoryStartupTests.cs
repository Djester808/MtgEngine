using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Api.Services.PriceHistory;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The app started with its own database settings (#60). <see cref="ApiFactory"/> puts a database in
/// memory in place of the app's, so it cannot show where the app opens one; this host keeps it.
/// </summary>
public sealed class DataDirectoryStartupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mtg-start-").FullName;
    private readonly string _data;

    public DataDirectoryStartupTests() => _data = Path.Combine(_root, "data");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Host(params (string Key, string Value)[] settings) : WebApplicationFactory<Program>
    {
        public LogCapture Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Secret", new string('k', 64));
            builder.UseSetting("Anthropic:ApiKey", "sk-ant-test-not-a-real-key");
            foreach (var (key, value) in settings)
                builder.UseSetting(key, value);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton<ILoggerProvider>(Logs);
                services.ConfigureAll<HttpClientFactoryOptions>(o =>
                    o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = new ApiFactory.NoNetwork()));
            });
        }

        /// <summary>The file the app's own DbContext opens; its pool lets go of it.</summary>
        public string DatabaseFile()
        {
            using var scope = Services.CreateScope();
            var connection = (SqliteConnection)scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>().Database.GetDbConnection();
            SqliteConnection.ClearPool(connection);
            return connection.DataSource;
        }
    }

    [Fact]
    public void Everything_the_app_keeps_is_in_the_data_folder()
    {
        using var host = new Host(("Data:Directory", _data));

        host.Services.GetRequiredService<IScryfallService>();

        Assert.Equal(Path.Combine(_data, "mtgengine.db"), host.DatabaseFile());
        Assert.True(File.Exists(Path.Combine(_data, "mtgengine.db")));
        Assert.True(Directory.Exists(Path.Combine(_data, "bulk-data")));
        Assert.True(Directory.Exists(Path.Combine(_data, "card-cache")));
        Assert.Equal(Path.Combine(_data, "price-history"), host.Services.GetRequiredService<IOptions<PriceBackfillOptions>>().Value.Directory);
    }

    [Fact]
    public void A_price_folder_of_its_own_wins_over_the_data_folder()
    {
        var own = Path.Combine(_root, "prices");
        using var host = new Host(("Data:Directory", _data), ("PriceBackfill:Directory", own));

        Assert.Equal(own, host.Services.GetRequiredService<IOptions<PriceBackfillOptions>>().Value.Directory);
        host.DatabaseFile();
    }

    [Fact]
    public void A_connection_string_puts_the_database_elsewhere_and_only_its_path_is_logged()
    {
        var file = Path.Combine(_root, "own.db");
        using var host = new Host(
            ("Data:Directory", _data),
            ("ConnectionStrings:Default", $"Data Source={file};Pooling=False;Default Timeout=37"));

        host.Services.GetRequiredService<IScryfallService>();

        Assert.True(File.Exists(file));
        Assert.False(File.Exists(Path.Combine(_data, "mtgengine.db")));
        var line = Assert.Single(host.Logs.Entries, e => e.Message.StartsWith("Data:", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal(
            $"Data: database {file}, bulk files {Path.Combine(_data, "bulk-data")}, card cache {Path.Combine(_data, "card-cache")}, price files {Path.Combine(_data, "price-history")}",
            line.Message);
        Assert.DoesNotContain(host.Logs.Entries, e => e.Message.Contains("Timeout=37", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_empty_database_is_a_warning_with_its_full_path_and_an_old_one_is_not(bool relative)
    {
        var file = Path.Combine(_root, "own.db");
        var source = relative ? Path.GetRelativePath(Environment.CurrentDirectory, file) : file;
        var setting = ("ConnectionStrings:Default", $"Data Source={source};Pooling=False;Default Timeout=37");

        using (var first = new Host(setting, ("Data:Directory", _data)))
        {
            first.CreateClient();
            var warning = Assert.Single(first.Logs.Entries, e => e.Message.Contains("new empty one", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Equal($"No database at {file}, a new empty one was created", warning.Message);
        }

        using var second = new Host(setting, ("Data:Directory", _data));
        second.CreateClient();
        Assert.DoesNotContain(second.Logs.Entries, e => e.Message.Contains("new empty one", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Data:Directory", "data", "Data:Directory must be a full path, such as /data.")]
    [InlineData("ConnectionStrings:Default", "Data Source=:memory:", "ConnectionStrings:Default must name a database file, not an in-memory database.")]
    public void A_wrong_setting_stops_the_start(string key, string value, string sentence)
    {
        // Were the setting not refused, the database would be made here and not in the start folder.
        using var host = new Host(
            ("Data:Directory", _data),
            ("ConnectionStrings:Default", $"Data Source={Path.Combine(_root, "own.db")};Pooling=False"),
            (key, value));

        var error = Assert.ThrowsAny<Exception>(() => host.CreateClient());

        Assert.Equal(sentence, Assert.IsType<ConfigurationException>(error.GetBaseException()).Message);
    }
}
