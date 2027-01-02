using Microsoft.EntityFrameworkCore;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Data;

internal static class OwnCards
{
    /// <summary>The query filter that hides the cards of a deleted collection.</summary>
    internal const string LiveFilter = "CardsOfLiveCollections";

    private static readonly string[] _filters = [LiveFilter];

    /// <summary>
    /// For a read that loads <see cref="Collection.Cards"/> through the collection. The collection's own
    /// filter already leaves deleted ones out, and repeating it on the cards makes SQLite build the card
    /// rows of every live collection, of all users, before it picks these (#1301). One statement still
    /// reads both, so a card added meanwhile cannot tear them apart. Without that filter EF no longer
    /// sorts the cards by id, so a read whose answer follows their order has to ask for it.
    /// </summary>
    internal static IQueryable<Collection> WithOwnCards(this IQueryable<Collection> collections) =>
        collections.IgnoreQueryFilters(_filters);
}
