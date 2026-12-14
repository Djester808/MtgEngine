using System.Security.Cryptography;
using System.Text;

namespace MtgEngine.Api.Services;

/// <summary>
/// Builds the cache version for an AI result from every model that shaped it.
/// </summary>
/// <remarks>
/// A cached answer is stale when any model behind it changes, not only the one that wrote
/// the final text: deck suggestions carry synergy scores, which carry the commander
/// analysis. So the version folds in the id of every contributing role, and moving any of
/// them in configuration turns the cache over by itself.
/// <para>
/// The ids are hashed rather than written out, so the version has a fixed length whatever
/// the ids are — four dated ids written out would overflow the 64-character
/// <c>ModelVersion</c> column. The suffix stays readable and is still bumped by hand when a
/// prompt changes.
/// </para>
/// </remarks>
internal static class ModelCacheVersion
{
    /// <summary>
    /// <c>{8 hex of the ids}-{suffix}</c>. The ids are taken in the order given, so each
    /// caller passes its roles in a fixed order.
    /// </summary>
    public static string For(string suffix, params string[] modelIds) =>
        $"{ShortHash(string.Join('\n', modelIds))}-{suffix}";

    /// <summary>First 8 hex characters of the SHA-256 of <paramref name="s"/>.</summary>
    public static string ShortHash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..8];
}
