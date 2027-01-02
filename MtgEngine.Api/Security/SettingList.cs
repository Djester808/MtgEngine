namespace MtgEngine.Api.Security;

/// <summary>Reads a setting that is a list, without its blank entries.</summary>
internal static class SettingList
{
    /// <summary>
    /// The entries of <paramref name="key"/>. One value set on the key itself, without an index,
    /// counts as an entry: ignoring it would leave the operator with a setting that does nothing.
    /// </summary>
    public static string[] Read(IConfiguration config, string key) =>
        [.. config.GetSection(key).GetChildren().Select(entry => entry.Value).Prepend(config[key])
            .OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value))];
}
