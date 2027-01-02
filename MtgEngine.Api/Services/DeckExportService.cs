using System.Globalization;
using System.Security;
using System.Text;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>
/// Writes one of the caller's decks in the list formats other tools read: plain text with board
/// headers, MTG Arena, MTGO .dek, Moxfield-style printing text and CSV. Each format carries
/// every board it can express and puts the commander where that format expects it. The syntax
/// and its sources are in CARD_COLLECTION_FEATURE.md, "Deck export".
/// </summary>
public sealed class DeckExportService(ICollectionService decks, ICardLookup cards)
{
    private static readonly string[] Formats = ["text", "arena", "mtgo", "moxfield", "csv"];

    private enum Section
    {
        Commander,
        Deck,
        Sideboard,
        Maybeboard,
    }

    /// <summary>Copies of one deck row in one section, split by finish.</summary>
    private sealed record Entry(Section Section, CollectionCardDto Card, int Nonfoil, int Foil, int Etched)
    {
        public int Total => Nonfoil + Foil + Etched;
    }

    public async Task<CollectionExport> ExportAsync(Guid deckId, string owner, string format, CancellationToken ct)
    {
        if (!Formats.Contains(format))
            throw new InvalidRequestException("Choose text, arena, mtgo, moxfield or csv.");
        // GetDeckAsync reads only the caller's own decks, and the query filter hides deleted ones.
        var deck = await decks.GetDeckAsync(deckId, owner, ct)
            ?? throw new ResourceNotFoundException("Deck not found");
        return Format(deck, format, cards.GetLocalMtgoId);
    }

    /// <param name="mtgoId">An MTGO catalog id for an oracle id, for a printing that has none of its own.</param>
    public static CollectionExport Format(DeckDetailDto deck, string format, Func<string, int?>? mtgoId = null)
    {
        var entries = Entries(deck);
        var stem = FileStem(deck.Name);
        return format switch
        {
            "arena" => new(Arena(deck.Name, entries), "text/plain; charset=utf-8", stem + "-arena.txt"),
            "mtgo" => new(Mtgo(entries, mtgoId), "application/xml; charset=utf-8", stem + ".dek"),
            "moxfield" => new(Moxfield(entries), "text/plain; charset=utf-8", stem + "-moxfield.txt"),
            "csv" => new(Csv(entries, deck.Categories), "text/csv; charset=utf-8", stem + ".csv"),
            _ => new(PlainText(entries), "text/plain; charset=utf-8", stem + ".txt"),
        };
    }

    /// <summary>
    /// Every row's copies, by section. A commander is one copy of its main-board row (CR 903.5a:
    /// the commander is one of the 100), so that copy moves to the Commander section and the
    /// rest of the row stays in the deck.
    /// </summary>
    private static List<Entry> Entries(DeckDetailDto deck)
    {
        var commanders = new[] { deck.CommanderOracleId, deck.SecondaryCommanderOracleId }
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var entries = new List<Entry>();
        foreach (var card in deck.Cards.OrderBy(Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id))
        {
            var section = card.Board switch
            {
                "side" => Section.Sideboard,
                "maybe" => Section.Maybeboard,
                _ => Section.Deck,
            };
            int nonfoil = card.Quantity, foil = card.QuantityFoil, etched = card.QuantityEtched;
            var commander = commanders.FindIndex(id => string.Equals(id, card.OracleId, StringComparison.OrdinalIgnoreCase));
            if (section == Section.Deck && commander >= 0 && nonfoil + foil + etched > 0)
            {
                commanders.RemoveAt(commander);
                var (n, f, e) = nonfoil > 0 ? (1, 0, 0) : foil > 0 ? (0, 1, 0) : (0, 0, 1);
                entries.Add(new Entry(Section.Commander, card, n, f, e));
                nonfoil -= n;
                foil -= f;
                etched -= e;
            }
            if (nonfoil + foil + etched > 0)
                entries.Add(new Entry(section, card, nonfoil, foil, etched));
        }
        return [.. entries.OrderBy(e => e.Section)];
    }

    /// <summary>The app's own list: "N Name" under Commander, Deck, Sideboard and Maybeboard headers.</summary>
    private static string PlainText(List<Entry> entries) =>
        Sections(entries, [Section.Commander, Section.Deck, Section.Sideboard, Section.Maybeboard],
            e => [$"{e.Total} {Name(e.Card)}"]);

    /// <summary>
    /// MTG Arena: an About section naming the deck, then Commander, Deck and Sideboard. Arena has
    /// no maybeboard, and names a multi-face card by its front face.
    /// </summary>
    private static string Arena(string deckName, List<Entry> entries)
    {
        var body = Sections(entries, [Section.Commander, Section.Deck, Section.Sideboard],
            e => [$"{e.Total} {FrontFace(Name(e.Card))}"], alwaysDeck: true);
        return $"About\nName {OneLine(deckName)}\n\n{body}";
    }

    /// <summary>
    /// The printing-exact list: "N Name (SET) number", one line per finish with *F* (foil) or
    /// *E* (etched). A row with no pinned printing is written by name only.
    /// </summary>
    private static string Moxfield(List<Entry> entries) =>
        Sections(entries, [Section.Commander, Section.Deck, Section.Sideboard, Section.Maybeboard],
            e => Finishes(e).Select(f => $"{f.Quantity} {Name(e.Card)}{Printing(e.Card)}{f.Marker}"));

    /// <summary>
    /// MTGO's .dek XML. The commander goes in the sideboard, where MTGO keeps it; MTGO has no
    /// maybeboard. CatID is the printing's MTGO catalog id (Scryfall's mtgo_id), another printing's
    /// when it has none (most paper-only printings, #272), and 0 when the card is not on MTGO.
    /// </summary>
    private static string Mtgo(List<Entry> entries, Func<string, int?>? mtgoId)
    {
        var xml = new StringBuilder()
            .Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n")
            .Append("<Deck xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n")
            .Append("  <NetDeckID>0</NetDeckID>\r\n")
            .Append("  <PreconstructedDeckID>0</PreconstructedDeckID>\r\n");
        foreach (var entry in entries.Where(e => e.Section != Section.Maybeboard))
        {
            var catId = (entry.Card.CardDetails?.Prices?.MtgoId ?? mtgoId?.Invoke(entry.Card.OracleId) ?? 0).ToString(CultureInfo.InvariantCulture);
            var sideboard = entry.Section is Section.Sideboard or Section.Commander ? "true" : "false";
            xml.Append("  <Cards CatID=\"").Append(catId)
                .Append("\" Quantity=\"").Append(entry.Total.ToString(CultureInfo.InvariantCulture))
                .Append("\" Sideboard=\"").Append(sideboard)
                .Append("\" Name=\"").Append(SecurityElement.Escape(MtgoName(entry.Card)))
                .Append("\" />\r\n");
        }
        return xml.Append("</Deck>\r\n").ToString();
    }

    /// <summary>One row per row and finish. Board is commander, main, side or maybe.
    /// Double literal pipes in names so the spaced separator is unambiguous.</summary>
    private static string Csv(List<Entry> entries, DeckCategoryDto[] categories)
    {
        var names = categories.ToDictionary(c => c.Id, c => c.Name.Replace("|", "||", StringComparison.Ordinal));
        var csv = new StringBuilder("quantity,name,board,setCode,collectorNumber,finish,scryfallId,oracleId,categories\r\n");
        foreach (var entry in entries)
        {
            var board = entry.Section switch
            {
                Section.Commander => "commander",
                Section.Sideboard => "side",
                Section.Maybeboard => "maybe",
                _ => "main",
            };
            var pinned = entry.Card.ScryfallId is not null;
            foreach (var (quantity, finish, _) in Finishes(entry))
            {
                object?[] values = [quantity, Name(entry.Card), board, pinned ? entry.Card.CardDetails?.SetCode : null,
                    pinned ? entry.Card.CardDetails?.CollectorNumber : null, finish, entry.Card.ScryfallId, entry.Card.OracleId,
                    string.Join(" | ", entry.Card.CategoryIds.Select(id => names[id]))];
                csv.Append(string.Join(",", values.Select(CsvCell.Format))).Append("\r\n");
            }
        }
        return csv.ToString();
    }

    private static string Sections(List<Entry> entries, Section[] sections, Func<Entry, IEnumerable<string>> lines, bool alwaysDeck = false)
    {
        var text = new StringBuilder();
        foreach (var section in sections)
        {
            var inSection = entries.Where(e => e.Section == section).ToList();
            if (inSection.Count == 0 && !(alwaysDeck && section == Section.Deck))
                continue;
            if (text.Length > 0)
                text.Append('\n');
            text.Append(section).Append('\n');
            foreach (var line in inSection.SelectMany(lines))
                text.Append(line).Append('\n');
        }
        return text.ToString();
    }

    private static IEnumerable<(int Quantity, string Finish, string Marker)> Finishes(Entry entry)
    {
        if (entry.Nonfoil > 0)
            yield return (entry.Nonfoil, "nonfoil", "");
        if (entry.Foil > 0)
            yield return (entry.Foil, "foil", " *F*");
        if (entry.Etched > 0)
            yield return (entry.Etched, "etched", " *E*");
    }

    private static string Printing(CollectionCardDto card) =>
        card.ScryfallId is not null && card.CardDetails is { SetCode: { Length: > 0 } set, CollectorNumber: { Length: > 0 } number }
            ? $" ({set.ToUpperInvariant()}) {number}"
            : "";

    private static string Name(CollectionCardDto card) => OneLine(card.CardDetails?.Name ?? card.OracleId);

    private static string FrontFace(string name)
    {
        var split = name.IndexOf(" // ", StringComparison.Ordinal);
        return split < 0 ? name : name[..split];
    }

    /// <summary>
    /// MTGO names a double-faced, adventure or flip card by its front face ("Kessig Prowler",
    /// "Murderous Rider", "Nezumi Shortfang") and joins a split card's halves with a bare slash
    /// ("Refuse/Cooperate"). The catalog keeps no layout, so a card is split when it has one
    /// face image and its first half is not a permanent, or is a Room (Duskmourn's split
    /// enchantments); an adventure's or flip card's first half is a permanent.
    /// </summary>
    private static string MtgoName(CollectionCardDto card) =>
        card.CardDetails is { } details && (details.ImageUriNormalBack is not null || IsPermanentHalf(details))
            ? FrontFace(Name(card))
            : Name(card).Replace(" // ", "/", StringComparison.Ordinal);

    private static bool IsPermanentHalf(CardDto details) =>
        details.CardTypes.Any(t => t is CardTypeDto.Creature or CardTypeDto.Artifact or CardTypeDto.Enchantment
            or CardTypeDto.Land or CardTypeDto.Planeswalker or CardTypeDto.Battle)
        && !details.Subtypes.Contains("Room", StringComparer.OrdinalIgnoreCase);

    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>The deck name as a file name: letters and digits, other runs as one hyphen.</summary>
    private static string FileStem(string name)
    {
        var stem = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
                stem.Append(c);
            else if (stem.Length > 0 && stem[^1] != '-')
                stem.Append('-');
        }
        var text = stem.ToString().Trim('-');
        if (text.Length > 60)
            text = text[..60].TrimEnd('-');
        return text.Length == 0 ? "deck" : text;
    }
}
