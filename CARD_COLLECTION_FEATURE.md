# Card Collection Feature Documentation

## Overview

The Card Collection feature allows users to:
- **Create and manage multiple collections** - Organize cards into named collections (e.g., "Modern Staples", "My Cube", "Vintage")
- **Track owned cards** - Add cards you own with quantity tracking, foil status, and custom notes
- **Build decks from your collection** - Use cards from your collections to construct decks
- **View card details** - See full card information including artwork, mana costs, and abilities from Scryfall

## Architecture

### Catalog boundary

Saved decks and collections use `Collection` and `CollectionCard`. Entries retain their printing IDs and finish quantities. `MtgEngine.Domain.Models.CardDefinition` and `ICardLookup` provide the existing catalog data and printing resolution. Game execution models, admission policies and the executable card project have been removed; deck and collection behavior remains independent of gameplay.

### Domain Models

#### Collection
Represents a user's card collection with metadata:
- **Id**: Unique identifier
- **UserId**: Owner of the collection
- **Name**: Collection name (required)
- **Description**: Optional description
- **Cards**: List of owned cards in this collection
- **CreatedAt/UpdatedAt**: Timestamps

#### CollectionCard
Represents a specific card instance owned in a collection:
- **Id**: Unique identifier
- **CollectionId**: Parent collection
- **OracleId**: Card's Oracle ID (from Scryfall)
- **ScryfallId**: Specific card printing ID
- **Quantity**, **QuantityFoil**, **QuantityEtched**: How many copies you own in each finish.
  A write may not raise a finish the pinned printing does not come in (#633, see
  "Finishes per printing")
- **Notes**: Custom notes about the card
- **AddedAt**: When added to collection

### Database Schema

Uses Entity Framework Core with SQLite (can be changed to PostgreSQL/SQL Server):
- **Collections** table - User's collections with cascade delete
- **CollectionCards** table - Cards in collections with foreign key to Collection
- A collection has one row per printing, board and language. Unpinned rows use OracleId
  in place of the printing id.

## API Endpoints

### Collections Management

#### GET /api/collections
List all collections for the current user.
```http
GET /api/collections
```
**Response**: `CollectionDto[]`
```json
[
  {
    "id": "guid",
    "name": "Modern Staples",
    "description": "Cards for modern format",
    "cardCount": 247,
    "createdAt": "2026-01-15T10:30:00Z",
    "updatedAt": "2026-04-23T15:45:00Z"
  }
]
```

#### GET /api/collections/{collectionId}
Get a specific collection with all cards.
```http
GET /api/collections/550e8400-e29b-41d4-a716-446655440000
```
**Response**: `CollectionDetailDto`
```json
{
  "id": "guid",
  "name": "Modern Staples",
  "description": "Cards for modern format",
  "createdAt": "2026-01-15T10:30:00Z",
  "updatedAt": "2026-04-23T15:45:00Z",
  "cards": [
    {
      "id": "guid",
      "oracleId": "e95a0f49-39fa-4bef-b83d-3f08fe85f4d0",
      "scryfallId": "c0e3a3d4-2f8d-4b5e-9c3a-1d2e4f5a6b7c",
      "quantity": 2,
      "isFoil": false,
      "notes": "Playset for main deck",
      "addedAt": "2026-02-01T12:00:00Z",
      "cardDetails": {
        "cardId": "e95a0f49-39fa-4bef-b83d-3f08fe85f4d0",
        "oracleId": "e95a0f49-39fa-4bef-b83d-3f08fe85f4d0",
        "name": "Lightning Bolt",
        "manaCost": "{R}",
        "manaValue": 1,
        "cardTypes": ["Instant"],
        "subtypes": [],
        "supertypes": [],
        "oracleText": "Lightning Bolt deals 3 damage to any target.",
        "power": null,
        "toughness": null,
        "startingLoyalty": null,
        "keywords": [],
        "imageUriNormal": "https://cards.scryfall.io/...",
        "colorIdentity": ["R"],
        "artist": "Christopher Rush",
        "setCode": "LEA"
      }
    }
  ]
}
```

#### GET /api/collections/owned-oracle-ids
Every OracleId the current user owns a copy of, across all of their collections.
```http
GET /api/collections/owned-oracle-ids
```
**Response**: `string[]` — distinct OracleIds.

Decks and collections share the `Collections` table, so "owned" is the `IsDeck = false`
half of it: a card listed in a deck is not a card you own, which is the entire question
the deck grid asks in order to grey out the cards you are missing. Rows whose copies have
gone to zero (`Quantity + QuantityFoil == 0`) are placeholders and do not count.

#### POST /api/collections
Create a new collection.
```http
POST /api/collections
Content-Type: application/json

{
  "name": "Modern Staples",
  "description": "Cards for modern format"
}
```
**Response**: `CollectionDetailDto` (201 Created)

#### PUT /api/collections/{collectionId}
Update a collection's metadata.
```http
PUT /api/collections/550e8400-e29b-41d4-a716-446655440000
Content-Type: application/json

{
  "name": "Modern Staples - Updated",
  "description": "Updated description"
}
```
**Response**: `CollectionDetailDto` (200 OK)

#### DELETE /api/collections/{collectionId}
Delete a collection and all its cards. `DELETE /api/decks/{deckId}` behaves the same way.
```http
DELETE /api/collections/550e8400-e29b-41d4-a716-446655440000
```
**Response**: 204 No Content, with the Undo headers (`X-Compleat-Undo-Kind: delete`, a
five-second expiry). See "Delete is undoable" below.

#### Delete is undoable (MtgEngine#27)
A delete **hides** the collection rather than removing its rows: it sets
`Collection.DeletedAt` and records a `Removed` history event per row. Global query filters
make a hidden collection invisible everywhere: its cards, its owned-oracle ids, its
forum post and every comment on that post (both are filtered by their deck being visible).
A hidden deck's discussion therefore drops out of the forum list, the post page (404),
public profiles and comment history, and comes back unchanged on Undo — the same ids,
timestamps, and other users' comments.

- **Undo** is `POST /api/collections/undo/{token}`, the same mechanism as edit/move:
  owner-scoped, single-use, five seconds. It clears `DeletedAt` and records `Added`
  events. A stranger gets 404; a spent or expired token gets 409.
- **Purge**: `DeletedCollectionPurgeWorker` runs hourly and permanently deletes
  collections hidden for longer than `DeletedCollections:RetentionDays` (default 30,
  at least 1), with their cards, posts and comments, in one transaction.
- Code that must see hidden rows (Undo, the purge, account deletion, the username rename
  of forum authors, the commander seeder) uses `IgnoreQueryFilters()`. Deleting an account
  removes its hidden collections too.
- The same forum filters also drop a post or comment a moderator hid (`HiddenAt`, MtgEngine#139;
  see "Reporting, hiding and blocking" in `USER_PROFILE_FEATURE.md`), and a hidden post takes
  its comments with it.

### Wishlist and trade binders (#119)

A non-deck collection has a `kind` (`Collection.Kind`, migration `AddCollectionKind`, default
`collection` for every existing row): `collection` (owned cards), `wishlist` (cards wanted, **not
owned**) or `trade` (owned cards offered for trade). `POST /api/collections` takes an optional
`kind` (`[RegularExpression]`, anything else is a 400); `CollectionDto` and `CollectionDetailDto`
carry it. Kind is set at creation; there is no change-kind route yet.

**Wanted is not owned.** Every "owned" read leaves wishlists out: `GET /api/collections/owned-oracle-ids`,
`GET /api/collections/owned` (`CollectionOwnershipService`), the public collection summary, the
profile's `Collections`, `CardsOwned`, `DistinctCards` and private `CollectionValueUsd` /
`CopiesValued` (`ProfileService`, see `USER_PROFILE_FEATURE.md`), and the wishlist's own deck
arithmetic. A wishlist is not valued: `CollectionValueSnapshotWorker` skips it and
`GET /api/collections/{wishlistId}/value-history` is 404, the same as a deck. Reads scoped to one
collection (its page, Insights, export, import) still read that wishlist's own rows. Trade binders
are owned and count everywhere owned cards count.

| Route | What it does |
|---|---|
| `POST /api/wishlist/cards` `{ oracleId, quantity }` | Want at least `quantity` (1–99) copies of a card. Creates the user's wishlist ("Wishlist") on first use; otherwise uses their oldest wishlist. |
| `POST /api/wishlist/from-deck/{deckId}` | Raise each wanted count to at least the positive `missing` count from deck ownership (#880). The optional JSON body `{ "includeBasicLands": true }` counts basic lands. No body, `{}` and `false` for the field all assume them. Another user's deck or a collection id is 404 ProblemDetails. |
| `GET /api/wishlist/wanted-by-decks` | Returns `WantedCardDto[]` sorted by name. Counts every board except `maybe`, including `commander`, and assumes basic lands are owned. Each row gives `oracleId`, `name`, `missing` (the largest single deck's need less owned copies) and `decks` (names of the decks that are short). |
| `GET /api/public-collections/{username}/trade` | Anonymous, `no-store`, `public-read` rate limit. `PublicTradeList` `{ username, cards: [{ oracleId, name, count }], total }`: every trade-kind collection summed by card over all finishes. At most `MaxTradeCards` (500) cards, the first 500 by oracle id so the cut is stable, then sorted by name; `total` is how many cards the list holds in all. |

**Adds are idempotent.** A wanted count is *raised* to the requested one, never added to and never
lowered, so a retried add (or the deck action run twice) changes nothing and reports the card as
`cardsUnchanged`. Both adds answer `WishlistAddResultDto` `{ wishlistId, cardsAdded, cardsUnchanged }`.
A card's wanted count is its copies on **every** row of the wishlist, in any printing, board or
finish, so pinned or foil rows put there by a text or CSV import or by the generic add-card route
count too. An add puts only the shortfall on the card's unpinned main-board nonfoil row, creating
that row if it is missing. Adds for one user run one at a
time (a keyed `SemaphoreSlim`), so two first adds cannot create two wishlists. Each add is one
`SaveChangesAsync`, with its history events (`Added`, `QuantityChanged`) in the same save.
The from-deck action resolves printings before taking the SQLite write lock, then reads the
deck, inventory and wishlist and saves in one write transaction. If a deck edit introduced a new
selection during lookup, it releases the lock, resolves that selection and reads again.
If all three attempts find a new selection, the action returns 409 without saving a wishlist.

The user lock does not cover the generic `POST /api/collections/{wishlistId}/cards`. When that route writes the
same row between a wishlist add's read and its save, the save fails on the unpinned unique index
(or the row's concurrency check), and the add clears its tracked changes and runs once more from
what is stored, so it folds into the other write. A second collision is a 409 ProblemDetails
(`InvalidResourceStateException`), never a 500.

**The shared trade list: counts are public, money is not.** It is published under the same opt-in
as the public collection summary (`PUT /api/profile/me/collection-visibility`): private by default,
404 when sharing is off, the account is deleted or the name is unknown. It carries card names and
counts only: no price of any kind, no printing, condition, language, note, tag or collection name.
Names come from the local catalogue only, so an anonymous read never queues a live Scryfall lookup;
a card the catalogue lacks reads "Unknown card". Matching another user's wants against this list is
out of scope until moderation exists.

Tests: `CollectionKindTests` (kinds, wanted-not-owned across the three owned reads, the trade list's
sums, its JSON carrying no money or private field, the opt-in, the 500-card cap), `WishlistTests`
(create once, retry, raise-never-lower, deck missing net of owned and trade copies, a fully owned
deck, owner and deck guards, wanted-by-decks, the insert race and its 409), `ProfileServiceTests`
and `CollectionValueHistoryTests` (wishlists not counted, priced or valued),
`CollectionKindEndpointTests` (kind validation, the anonymous trade list's exact field names,
wishlist validation, retry and the 404 ProblemDetails). `PublicDtoPrivacyTests` walks the new
anonymous action with every other one.

### Collection Cards Management

#### POST /api/collections/{collectionId}/cards
Add a card to a collection (increments quantity if already exists).
```http
POST /api/collections/550e8400-e29b-41d4-a716-446655440000/cards
Content-Type: application/json

{
  "oracleId": "e95a0f49-39fa-4bef-b83d-3f08fe85f4d0",
  "scryfallId": "c0e3a3d4-2f8d-4b5e-9c3a-1d2e4f5a6b7c",
  "quantity": 2,
  "quantityFoil": 0,
  "notes": "Playset for main deck"
}
```
**Response**: `CollectionCardChangedDto` (201 Created for a new row, 200 when copies fold
into an existing one): every `CollectionCardDto` field plus `summary` (see "Card changes
answer with the page's totals" below).

All finishes share the row's note (#1009). Adding a foil to a regular row, for example, fills an
empty note or appends only new lines by the move rule under "Card notes" below. Repeating the
add increments the quantity again but keeps each existing line once. An omitted or blank note
leaves the stored note alone. A join past 4,000 characters refuses the whole add with the same
400 message as a move. The row, including every finish count, stays unchanged.

**A printing's finishes bound the add** (#633). When `scryfallId` names a printing, a positive
`quantity`, `quantityFoil` or `quantityEtched` for a finish that printing does not come in (see
"Finishes per printing" below) is a 400 ProblemDetails with the fixed `Detail`
`This printing doesn't come in etched.` (or `nonfoil.` / `foil.`), checked before anything is
written. An add without a printing, or for a printing the catalogue cannot read, is not checked.
Nor is an add to a deck: a deck lists cards to play, and its adds (search, suggestions, AI build,
copies of shared decks) pin the card's default printing without regard to finish.
Deck import checks the selected printing separately and reports refused finishes per line (#128).
About 290 cards have a foil-only default printing in the oracle file (Zaffai C21 4, Master of
Waves DDT 1), and about 860 have a foil-only newest printing, so checking decks would refuse those
cards outright.

**Card ids are Guids** (#30). `oracleId` and `scryfallId` here and on PUT carry `[CardId]`,
as do the deck commander ids and every AI/synergy request id (apply-plan, ai-build,
suggestions, synergy, synergy batch) and the candidates query, so anything that is not a
Guid is a 400 before the service runs. Route ids (`/api/cards/{oracleId}`,
`/api/commanders/{oracleId}`, `/api/explore/...`, `printings/{scryfallId}`) have a `:guid`
constraint, so a malformed one is a 404. `ScryfallService` checks again at its boundary,
because these ids name files in the Scryfall disk cache: a non-Guid id returns "not found"
with no disk or network access. Before this, `..\..\x` read and wrote files outside the
cache directory.

Any Guid spelling is accepted and canonicalised (`CardId.Normalize`) to Scryfall's
lower-case hyphenated form wherever it is stored or looked up: collection rows, deck
commanders, the bulk catalog and the disk cache. An upper-case or braced id finds the same
card and the same row. Tests: `CardIdValidationTests` (service and route templates),
`CardIdEndpointTests` (real pipeline), `CardIdCanonicalTests` (catalog and stored rows).

#### GET /api/collections/{collectionId}/cards/{cardId}
Get a specific card from a collection.
```http
GET /api/collections/550e8400-e29b-41d4-a716-446655440000/cards/guid
```
**Response**: `CollectionCardDto` (200 OK)

#### PUT /api/collections/{collectionId}/cards/{cardId}
Update a card's finish counts, printing, notes or location.
```http
PUT /api/collections/550e8400-e29b-41d4-a716-446655440000/cards/guid
Content-Type: application/json

{
  "quantity": 3,
  "quantityFoil": 1,
  "notes": "Updated notes"
}
```
**Response** (200 OK). Without a fold, `CollectionCardChangedDto` contains the edited row
and `summary` (null for a deck), with no `removedIds` property.

Changing `scryfallId` to a printing already held on the same board in the same language
folds the edited copies into that row (#882). The survivor joins the notes by the transfer
rule below and takes missing condition and location from the source. Wishlists have no location. Explicit
notes and location edits win, including clears. `CollectionCardFoldedDto` contains the
surviving row and `removedIds: [cardId]`. The server skips the summary calculation and
omits `summary` so the client reloads the page and owned counts. Undo restores both
rows with their original finish counts and metadata.

On both collection and deck edits, a known printing of another card returns 400
(`That printing belongs to a different card.`). An unknown printing is allowed unless
another card already holds it on that board in that language, which returns 409
(`That printing is already saved under a different card.`).
Single-card moves, bulk moves and collection merges return the same 409 with no changes
and no Undo, even when two selected cards would cause the conflict.

The same finish check as the add applies (#633), with the same 400 and nothing written. On the
row's own printing only a finish whose count the edit raises is checked, so a count saved before
the rule (an etched copy of a printing with no etched finish) stays as it is while other counts
change. A `scryfallId` that moves the row to another printing is checked against every finish
the row will hold. Deck rows are not checked (see the add). The CSV/text import checks each
line (#651). Move/merge routes skip the check because a move or language split keeps the row's
printing and only carries copies that already exist.

#### DELETE /api/collections/{collectionId}/cards/{cardId}
Remove a card from a collection.
```http
DELETE /api/collections/550e8400-e29b-41d4-a716-446655440000/cards/guid?seen.board=main&seen.quantity=1&seen.quantityFoil=0&seen.quantityEtched=0
```
**Response**: `CollectionCardsChangedDto` (200 OK) — `{ rows: [], removedIds: [cardId], summary }`.
Until #115 this was 204 No Content.

Both the collection and deck DELETE accept the optional PUT snapshot in the query (#952).
Send all four fields, including zeroes, with no body. Use the displayed `seen.board`
(`main`, `side` or `maybe`, with seeded commanders shown as `main`) and `seen.quantity`,
`seen.quantityFoil` and `seen.quantityEtched` (each 0 or more). A row can hold more than
9,999 copies of one finish after a second add or a move, so no `seen` count is capped at
9,999 (#997); every `seen` object and array follows this. A partial or invalid check
returns 400. The server compares the snapshot under the write lock. A mismatch returns
409 (`This card changed. Reload and try again.`) and leaves the row, history and Undo unchanged.
Omitting the snapshot still removes the entire current row.

#### Card changes answer with the page's totals (#115)
The collection page used to refetch its page (`POST .../query`) after every card change, to
update the header count, the value line, Insights and the set filter. Most changes now
return those totals in the same request.

| Change | Response | Where the totals are |
|---|---|---|
| Add, edit without removal (`POST .../cards`, `PUT .../cards/{id}`) | `CollectionCardChangedDto` | `summary` |
| Edit that removes a row (`PUT .../cards/{id}`) | `CollectionCardFoldedDto` | `summary` omitted, refetch the page |
| Remove (`DELETE .../cards/{id}`) | `CollectionCardsChangedDto` | `summary` |
| Move one, move many (`POST .../cards/{id}/move`, `POST .../cards/move`) | `MoveCardResultDto`, `MoveCardsResultDto` | `summary`, of the **source** collection |
| Bulk (`POST .../cards/bulk`) | `CollectionBulkResponse` | `changes`: a `CollectionCardsChangedDto` with the edited rows (tag, untag, condition) or the removed ids (remove) |

`CollectionSummaryDto` is `{ totalRows, valuation, insights, setOptions }`, the whole-collection
half of `CollectionPageData`, computed by the same code (`CollectionReadService.Summarize`) from
the same snapshot cache, so it always equals what `POST .../query` reports next. The fields are
additive: a client that reads only the row keeps working. `summary` is null when the id names a
deck (the collection routes accept deck ids; decks have no collection page). Merge, rename and
Undo still answer without totals; the client refetches after those. `CollectionCardChanges`
wraps `UndoableCollectionChanges` and the bulk edit so each action still calls one service.
Tests: `CollectionCardChangesEndpointTests` (each change, then the page agrees).

#### POST /api/collections/{collectionId}/cards/{cardId}/move
Move copies of a card into another collection. Omit the quantities to move the whole row.
```http
POST /api/collections/{collectionId}/cards/{cardId}/move
Content-Type: application/json

{ "targetCollectionId": "guid", "quantity": 1, "quantityFoil": 0 }
```
**Response**: `MoveCardResultDto` — `{ target, sourceRemainder }`, where `sourceRemainder`
is null when the row moved whole and left the source, and `summary`, the source's new totals (#115).

The body also accepts the same optional `seen` object as PUT. It checks the source board
and all three counts again under the write lock. Without it, each omitted finish moves
all copies of that finish held at write time, including any added since the last read.
Explicit quantities are subtracted from current counts.

A `finish` in the body is refused with 400 before anything is read (see “Remove one finish”).
To move one finish, send all three quantities, with zero for each finish to keep.

#### POST /api/collections/{collectionId}/cards/move
Move several whole rows at once (multi-select in the UI). **All-or-nothing**: if any id is
no longer in the collection the whole batch is rejected, rather than moving some and
silently skipping the rest.
```http
POST /api/collections/{collectionId}/cards/move
Content-Type: application/json

{ "targetCollectionId": "guid", "cardIds": ["guid", "guid"] }
```
**Response**: `MoveCardsResultDto` — `{ cardsMoved, cardsFolded, copiesTransferred, removedCardIds, summary }`.

The body accepts the same optional `seen` array as bulk remove, one displayed row per id in
`cardIds` order. A changed row refuses the whole move with 409 and moves nothing.

#### POST /api/collections/{collectionId}/merge
Fold another collection's cards into this one.
```http
POST /api/collections/{collectionId}/merge
Content-Type: application/json

{ "sourceCollectionId": "guid", "deleteSource": false }
```
**Response**: `MergeCollectionsResultDto` — `{ cardsMoved, cardsFolded, copiesTransferred,
sourceDeleted, target }`. `target` is the collection header with an empty `cards` array;
the client refetches its page. Rename (`PUT /api/collections/{id}`) answers the same way,
so neither resolves every card.

A `finish` in the body is refused with 400 before anything is read (see “Remove one finish”):
a merge always folds whole rows.

A merge returns the Undo headers (`X-Compleat-Undo-Kind: merge`, five seconds, both
collection ids). Undo puts every row back where it was and, when `deleteSource` was
true, un-hides the source. It is refused with 409 if either collection changed since.

**Transfer semantics for moves and merges**
- Copies fold into the destination row for the same **(OracleId, ScryfallId, Board, Language)**.
- **What a fold keeps (#992).** One rule for each detail:
  - **Tags** of each finish join (next bullet). The row's own tag list joins too, ignoring case.
  - **Condition:** a finish the destination already holds keeps its own, even when unset.
    A finish it did not hold brings the source's. The row's condition is taken from the source
    only where the destination's is missing.
  - **Price paid:** a finish the destination already holds keeps its own. A finish it did not
    hold brings the source's. The row's price paid comes from the earlier acquisition.
  - **Date (and price at add):** a finish the destination already holds keeps its own. A finish
    it did not hold brings the source's. The row's come from the earlier acquisition.
  - **Location:** the source's only where the destination's is missing. A wishlist never takes one.
- **Tags of a finish (#992).** A finish both rows hold gets the tags of both: trimmed, no blanks,
  one of each ignoring case (the destination's spelling), sorted. It is the rule of the language
  migration. A join that adds to the destination's tags and passes 20 refuses the whole request
  with a 400 and writes nothing:
  `<card name> would have more than 20 <finish> tags. Remove some first.` (the name as in the
  note refusal below, `This card` when the catalogue lacks it). A list already past 20 that gains
  nothing stays, and a finish with no tags takes the source's list as it is. This covers single
  and bulk moves, collection merges and printing changes, and Undo brings the old tags back.
  **Inside one deck** (a board move, or a printing change that folds two rows) the limit does not
  apply (#1057): a deck has no tag editor and the move adds no tag, so the finish keeps the tags
  of both, however many. An import is not a fold: the file **sets** a finish's tags, the joined
  tags of all its lines for that finish (see "All CSV and text sources set totals").
- **Card notes (#972).** The destination keeps its note and appends, on new lines, only the
  source lines it does not already have. Lines are compared whole, ignoring edge spaces, and
  keep their order, so moving the same note again adds nothing. Blank lines in the source stay
  only between two appended lines with nothing else between them. With no new line the note is
  unchanged. The same rule applies to language moves, imports and adding a card to a row that
  already exists. If the result would exceed
  4,000 characters including the line breaks, the entire request returns 400 and writes
  nothing: `The joined note of <card name> is longer than 4,000 characters. Shorten one of the two notes.`
  The name comes from the local catalogue, or `this card` when the catalogue lacks it. A refused
  move or merge also names the printing, such as `Sol Ring (C21 263)`, when the two collections
  hold more than one printing of the card.
  Only a join is checked: a single note already past the limit (from an earlier migration)
  moves or stays as it is.
- **Acquisition data travels with the copies**: the moved row keeps its original
  `AddedAt` and price-at-add, because it is the same physical card. When two rows fold
  together the *earlier* acquisition wins, so the surviving row still describes the
  oldest copy in it. Resetting these would restate when a card was acquired and wipe the
  baseline the price-change display compares against.
- Both collections' `UpdatedAt` are bumped. Decks and collections share the table, so a
  transfer works between either — ownership is what is checked.
- Errors: unknown or unowned collection → 404, self-merge / self-move / moving more
  copies than are held / moving nothing → 409 (via `AiExceptionHandler`).

#### DELETE /api/collections/{collectionId}/cards/by-oracle/{oracleId}
Remove all copies of a card (by OracleId) from a collection.
```http
DELETE /api/collections/550e8400-e29b-41d4-a716-446655440000/cards/by-oracle/e95a0f49-39fa-4bef-b83d-3f08fe85f4d0
```
**Response**: 204 No Content

### Deck Building

#### Deck history (#866)

Writer inventory on origin/master, under `MtgEngine.Api/Services`. Method names below omit the
`Async` suffix. Each affected deck owns its own history, including both ends of a transfer.

| File | Writers and callers |
|---|---|
| CollectionService.cs | CreateDeck, UpdateDeck (name, format, commander pair, notes, cover and tags), UpdateCollection (also accepts deck ids), DeleteDeck and DeleteCollection via SoftDelete |
| CollectionService.cs | AddCardToCollection via PrepareAdd and AddPreparedCard (insert, SQL increment or adopt unpinned, then finish and location SQL), PrepareUpdate and UpdatePreparedCard (including board moves, printing, split and fold via TransferCopies and FoldInto), RemoveCardFromCollection, PrepareDeckEdit and EditPreparedDeckCards (bulk, including client-applied swaps). RemoveRow and ClearDepartingCommanders participate in the same action. |
| CollectionService.cs | PrepareMove and MovePreparedCard, MoveCards and MergeCollections all use FoldInto. ReplaceCardCopies adds and removes in one swap. |
| UndoableCollectionChanges.cs, CollectionMutationUndoService.cs | Add, Update, Remove, DeckBulk, Move, MoveMany, Merge, DeleteDeck and DeleteCollection wrap the writers above via Record. TryUndo restores rows, visibility and commanders. |
| DeckCategoryService.cs | Save (create or rename), Order, Delete and Assign. Delete and Assign write row choices directly in SQL. |
| StorageLocationService.cs | Delete clears locations across decks, including hidden decks, in SQL. |
| DeckImportService.cs, PublishedDeckCopyService.cs | CreateDeckWithCards writes one Import or Copy entry counting all copies. Both commanders are set on creation when supplied. |
| Community/ExploreDeckCopyService.cs | Copy creates a deck and adds its cards. |
| DeckLibraryService.cs, CommanderDeckSeeder.cs | Duplicate copies rows and categories. Seed calls CreateDeck and saves several decks together. |
| AiBuildService.cs | BuildDeckCore and ApplyPlanCore call EnsureCommanderCards, EnsureCommanderCard and WritePlan. RefineDeckCore and ApplySwapsCore use ApplyProposedSwaps and ReplaceCardCopies. |

Edits, bulk board moves and single-card transfers check ownership and resolve card details
before Record opens its write transaction. Splits can need both printings. A bulk move
looks up each printing and each fallback oracle once, skipping rows already on the board.
Under the lock the writers recheck ownership and read current counts and fold targets.
A deleted or transferred collection or a missing row (including one lost in a fold)
returns 404. A row whose oracle or printing changed during lookup returns 409
(`This card changed. Reload and try again.`). A selected row that left the bulk move's
target board during the lookup returns 409 when no details were resolved for it.
These failures write no change, history or Undo.

Folder placement and rank (UpdateDeck, DeckLibraryService.Delete and OrderDecks) organize the
library separately. CollectionMetadataService and CollectionImportService target binders.
DeletedCollectionPurge.Purge, AccountManagementService.Credentials.cs Delete and
CommanderDeckSeeder.ClearSeed physically delete decks and cascade their history.

**Private API.** `GET /api/decks/{deckId}/history?page=1&pageSize=30` returns an array in
descending revision id order. Pages start at 1 and stop at 10000. Sizes are 1–100.
A page past the end is empty. Each item carries `id`, UTC `createdAt`, `kind`, nullable
`cardName`, `count`, `from` and `to`. Names can be unavailable when the local catalogue
has no match. Text labels are limited to 200 UTF-16 units. A page never loads the snapshot.

- `Add` counts copies added and a simple `Edit` reports the new copy total. `Remove`,
  `Move` and `Bulk` describe row changes. Boards or transfer names identify the ends.
  `Categories`, `Name`, `Format`, `Commander` and `Details` cover category and header edits.
- `Create`, `Copy`, `Seed`, `Import`, `Build`, `Swaps`, `Delete`, `Undo` and `Restore` are
  distinct actions. Creation starts from an empty deck with the new name. The bin and
  folder order remain separate. Restore never deletes the deck or moves it between folders.
- Consecutive adds, edits or moves of the same kind on the same owner's row within
  60 seconds (inclusive) share the first snapshot and receive a fresh revision id.
  Board moves must continue from the previous destination. Moving from main to side to
  maybe gives one entry. A move back to the starting board keeps both moves and their
  snapshots. Transfers between decks always land on a different row and
  stay separate, even if the decks have the same name.
  An intervening committed action ends the group. Imports, builds and swaps group
  successful writes from that operation only. A failed card leaves the preceding
  committed entry available to continue the group. Single adds, imports, builds, swaps
  and Explore copies resolve printing prices and display details before taking the write
  lock. Explore reuses those definitions for the response. Each incremental
  commit includes its history. An interrupted import can still leave a partially populated deck.

**Restore.** POST `/api/decks/{deckId}/history/{entryId}/restore` with JSON
`{"seen":123}` (the newest id on page one, positive signed 64-bit, body up to 1024 bytes).
A 204 means the deck now holds the state immediately before the selected entry.
Reload page one after any change, and after a 404 or 409: a quick change joins the newest
entry under a new id, so the old id is gone. Restoring the new `Restore` entry reverses the restore.
The deck lock and SQLite write transaction cover the revision check, replacement and
new history entry. Restore affects just this deck, even for a two-deck transfer.
Rows and categories return with their original ids and ordered assignments. Missing
catalogue entries retain their oracle and printing ids. Deleted physical locations
become null. A card moved to another deck or binder arrived there as a new row, so restoring
the deck it left brings its row back with the old id and leaves the moved copy where it is:
the owner then holds both. Restore and its reversal append owner-only `CollectionCardEvent` rows
in the same transaction. Copies are compared by oracle, printing, board and language. A board
move records a removal and an addition. A change in regular, foil or etched counts on a
matching row records one `QuantityChanged`, even at the same total. Unchanged counts and
metadata-only changes record nothing. Outstanding Undo tokens keep their expiry and existing row and commander
checks. An incompatible restore makes Undo return 409.

| Status | Detail or validation message |
|---|---|
| 400 | `Choose page 1 to 10000 and size 1 to 100.` or `Choose the latest revision.` |
| 404 | `Deck not found` for a binder, foreign, hidden or missing deck, or an entry outside this deck |
| 409 | `The deck changed. Reload its history.` or `The deck could not be restored.` |

**Storage.** The async save hook detects tracked changes. Set-based writers capture
before their SQL in the same transaction. The private Brotli-compressed JSON uses
the Undo row snapshot plus ordered categories, both commanders, format, name, notes,
description, cover and tags. The card modal's separate `CollectionCardEvent` trail
cannot supply these values. There is no backfill. Each capture keeps the newest 200
entries for that deck after grouping, in the same transaction. CacheCleanupWorker
also enforces that cap and removes entries older than 90 days on its daily sweep.
A hidden deck retains its history subject to this policy until physical deletion.

#### Editing deck cards (#849)

- `PUT /api/decks/{deckId}/cards/{cardId}` takes `quantity`, `quantityFoil`, optional
  `quantityEtched`, `scryfallId`, `board` (`main`, `side`, `maybe`), `notes`, `updateNotes`,
  `storageLocationId`, `updateLocation` and `seen`. Whenever you send `board`, include the
  row as displayed before the edit, for example
  `"seen": { "board": "main", "quantity": 4, "quantityFoil": 2, "quantityEtched": 1 }`.
  Omitting `seen` with a board returns 400 (`Include the board and counts you saw in 'seen'.`).
  Even without a destination board, a supplied `seen` must match the displayed board and
  all three counts. A mismatch returns 409 (`This card changed. Reload and try again.`) without
  changing the deck or issuing Undo. Unknown or unowned rows return 404.
- Omit the board or repeat the displayed board to set counts. Omitting `quantityEtched`
  keeps the row's etched count. A different board moves the requested copies and leaves
  the remainder on its original printing. In a move, omitting `quantityEtched` moves zero
  etched copies. Overdrawing a finish returns 409.
  Changing boards outside a deck returns 400.
- The printing applies to the edited copies. A known printing of another card returns 400.
  Whole moves keep the row id, date and prices unless the destination exists. Moves and
  printing changes use the transfer rule above, including the earlier acquisition's prices.
  On a fold the destination joins the notes and takes missing condition and location
  from the source. Explicit notes and location override those defaults and also
  apply to any remainder. To clear either field, send null with `updateNotes` or
  `updateLocation` set to true, respectively. The 200 response is the resulting flat card
  plus `remainder` (source row or null), `removedIds` and `clearedCommanders` (oracle ids).
- `DELETE /api/decks/{deckId}/cards/{cardId}` removes one row, leaves commander designations
  alone and returns 204. It takes the same optional four `seen.*` query fields as the
  collection DELETE above (#952). Unknown or unowned rows return 404.
- `POST /api/decks/{deckId}/cards/bulk` takes `cardIds` (1–500), `action` (`move` or `remove`)
  and `board` (required for moves). It moves whole rows, skipping those already there, or
  removes them. A missing deck, wrong owner or missing row rejects the batch with 404.
  The 200 response contains `rows` (each changed survivor once), `removedIds` and `clearedCommanders`.

**Bulk remove on decks and binders (#962).** Both the deck route above and
`POST /api/collections/{collectionId}/cards/bulk` accept an optional `seen` array for `remove`.
Send one displayed board and all three counts per id, in `cardIds` order, including zeroes.

```json
{"action":"remove","cardIds":["550e8400-e29b-41d4-a716-446655440000"],"seen":[{"board":"main","quantity":4,"quantityFoil":2,"quantityEtched":1}]}
```

The limit is 500 entries. With 500 GUIDs, `maybe` and three four-digit counts on every row,
the compact body is 57,540 bytes of the 2 MiB limit. A different array length or a null entry
returns 400. A missing row still returns 404. The server checks all rows inside the removal
transaction. A changed board or count returns one 409 (`Some cards changed. Reload and try again.`)
and writes no removals, history or Undo. Omitting `seen` keeps the previous behavior.

Single and bulk removals keep commander designations. Only a single or bulk move to
`side` or `maybe` clears a primary or secondary commander and reports it in
`clearedCommanders`, and only when it takes the last copy off `main` and the seeded
`commander` board combined.
A seeded `commander` row is shown as `main`, so asking for `main` leaves its board as it is.
All three routes offer one five-second Undo through the `X-Compleat-Undo` headers.
`POST /api/collections/undo/{token}` restores the rows and any changed commander pair. A newer
edit to those rows or that pair returns 409.

**Remove one finish (#1077).** `POST /api/collections/{collectionId}/cards/bulk` with `remove`
also takes an optional `finish`: `nonfoil`, `foil` or `etched`, the names the row metadata uses.
It is for a view filtered to one finish. The other bulk actions, the deck bulk route,
`POST .../cards/move`, `POST .../cards/{cardId}/move` and `POST .../merge` refuse a non-null
`finish` with 400 before reading or writing collections. To move just one finish of one row,
set `quantity`, `quantityFoil` and `quantityEtched` explicitly, with zero for each finish to keep.
The `detail` is `A finish can be chosen only for a collection bulk remove.`,
or `Choose nonfoil, foil or etched.` for a value that is not a finish. A value over 8 characters
fails binding on all these routes, with that second text under `errors`.

```json
{"action":"remove","cardIds":["550e8400-e29b-41d4-a716-446655440000"],"finish":"etched"}
```

Only that finish's copies and details leave each named row. A row that holds another finish
stays with its tags, location, condition, notes, price paid and date, and its history records
`QuantityChanged`. A row left empty is removed, as without `finish`. A named row with no copy in
that finish refuses the whole request with 409
(`Some selected cards have no copy in that finish. Reload and try again.`) and writes nothing.
Any other value is a 400 (`Choose nonfoil, foil or etched.`). `seen` is checked first and works
as above, with all three counts.

The response is `CollectionBulkResponse` `{ undoToken, expiresAt, affected, copiesRemoved,
changes }`. `affected` counts the rows that lost copies, `copiesRemoved` the copies (sent only
with `finish`), `changes.rows` holds the rows that stayed and `changes.removedIds` the rows that
went. The one `undoToken` goes to `POST /api/collections/undo/{token}` for five seconds, once. It
puts back every copy and row, and is refused with 409, restoring nothing, when a named row changed
or its printing was added again in between. Tests: `CollectionBulkFinishRemoveEndpointTests`.

#### Deck card categories (#863)

Deck detail returns `categories` in deck order, including empty categories. Every card
row carries `categoryIds` in its own order. Group by the **first** id only and count an
empty array as uncategorized. Main and Maybe can assign the same printing differently.
The order of the deck's categories does not change which one is main on a row.
Existing decks and rows start with empty lists. Ordinary deck and card edits leave
the lists alone.

Owner routes under `/api/decks/{deckId}/categories` use these contracts.

| Method and suffix | Request and result |
|---|---|
| GET | Ordered array of `{ id, name }`. |
| POST | `{ name }` appends a category and returns it with 201. |
| PUT `/{categoryId}` | `{ name }` renames in place and returns the same id and new name with 200. |
| PUT `/order` | `{ categoryIds }` includes every current category once in the new order. Returns 204. |
| DELETE `/{categoryId}` | Removes the category and its assignments. Cards stay in the deck. The next id becomes main if needed. Returns 204. |
| PUT `/cards` | `{ cardIds, categoryIds, action }` edits 1–500 row ids in this deck. Repeated row ids count once after checking the input size. Returns 204. |

For example, `{"cardIds":["<row id>"],"categoryIds":["<first id>","<second id>"]}`
sets a row's full list. The default action is `set`, with an empty list to clear.
`add` appends only missing ids in request order. `remove` drops only the supplied ids.
Writes check ownership and membership in one SQLite write transaction, including the
whole batch. Category changes advance the deck's `updatedAt`.

| Status | Fixed messages |
|---|---|
| 400 validation | `Enter a category name of 1 to 40 characters.` (trimmed UTF-16 length), `Send the category ids.`, `Send at most 40 category ids.` (deck order), `Choose 1 to 500 cards.`, `Send at most 10 category ids.` (per card), `Choose set, add or remove.` |
| 400 | `Choose each category only once.` |
| 404 | `Deck not found` (also hidden, foreign or binder), `Category not found`, `One or more cards no longer exist.` |
| 409 | `A category already has that name.` (invariant uppercase within the deck), `You can keep up to 40 deck categories.`, `The categories changed. Reload the deck.` (wrong order membership), `A card can have up to 10 categories.` |

Moving or splitting a row between boards keeps its ids. A fold keeps the destination's
order and appends missing source ids. A union over ten rejects the move. Category ids
never transfer between different decks. Duplicating a deck creates independent copies
of its categories and maps every row to the new ids. Existing Undo offers include the
ordered ids in their fingerprint. A newer assignment blocks Undo. A removed row can
come back without a category deleted in the meantime.

**Suggestions.** Deck detail includes `suggestedCategories` even on an empty deck.
The starter names are Ramp, Card draw, Removal, Board wipe, Protection, Recursion,
Win condition and Lands. For each unassigned row `suggestedCategory` is one name or
null. Assigned rows return null, and so does every card response other than deck
detail (add, edit, move, bulk). Suggestions save nothing. To accept one, use an
existing category or create it, then assign the id. `DeckCategoryRules` uses the
already resolved types and rules text and the local `CardRoleClassifier`. It makes
no requests. Lands take priority, then explicit wins, mass removal, protection,
recursion and damage to any target, then the classifier's mana, draw or removal role.
The real-card table in `DeckCardEditTests.Categories.cs` includes known misses.
Exsanguinate and Craterhoof Behemoth can win a game without saying “you win the game”,
so neither gets a suggestion. These rules cannot infer a deck's combos.

Published forum detail carries the same category names, order and per-row category ids for grouping.
The deck CSV includes the assigned names in row order. A literal pipe inside a name is
doubled so readers can split on ` | ` before decoding the names. Other deck list formats are unchanged.
`DeckLibraryTests` covers the category routes, limits, ownership and generated Swagger.
`DeckCardEditTests.Categories.cs` covers row changes, copies, Undo, publication and CSV.
`DeckLibraryLockTests` races an assignment against a deletion on separate connections.

#### Private deck list, folders and copying (#869)

`GET /api/decks` still returns a flat array for the signed-in account. Unfiled decks
come first, followed by folders in the same order as `GET /api/decks/folders`.
Within each group, unranked decks (including new copies) come first, most recently
edited first (`updatedAt` descending). Ranked decks follow in saved order, even after
edits. The deck id breaks ties. Existing accounts start with all decks unfiled and unranked.

| Owner list field | Meaning |
|---|---|
| `folderId` | Folder id or null. Also returned on deck detail. |
| `updatedAt` | Last deck change in UTC. Reordering, deleting a folder and a PUT with only `folderId` preserve this time. |
| `commanderName`, `secondaryCommanderName` | Name for the corresponding oracle id, null if absent or unresolved. |
| `coverUri` | The saved cover chosen by the owner, or null. |
| `autoCoverUri` | Display-only fallback (#1099). Null when a cover was chosen or no eligible picture is available. Never copy it into `coverUri` on save. |
| `priceUsd` | USD subtotal of priced Main copies, including seeded commanders. Null if there are no priced copies. An absent or unavailable pin uses the default printing. Each finish uses its own price on the selected printing. |
| `unpricedCount` | Main copies still missing a price after printing selection. A positive count means the subtotal is incomplete. |
| `brokenRuleCount` | Number of deck issues plus the number of issues on each flagged card. Null for an unsupported or missing format. Show Legal only when this is zero and `legalityComplete` is true. |
| `legalityComplete` | The verdict's `isComplete`. False for Oathbreaker, for unread copies on judged boards, or when there is no verdict. A complete check can still report violations. |
| `unreadCopies` | Copies across all finishes the catalogue could not resolve on judged boards. Includes Side for constructed and Oathbreaker, never Maybe. Zero when there is no verdict. |

For an automatic cover, try the primary commander, then the secondary. For each,
prefer a printing held on Main, falling back to the catalogue default even if the
commander has no row. Then try Main nonlands, then Main lands, each by descending
USD price per copy (the highest priced finish actually held on each row, unpriced
last). Break ties by name ignoring case, then oracle id, then printing id. As in the cover picker, use the front art crop or normal front image.
Skip images that fail the configured cover URL check and keep looking when neither
image works. The list reuses the local definitions read for prices and commander
names. Nothing is saved, and a catalogue timeout leaves `autoCoverUri` null.

The list reads decks, publication and rows in one SQL query. It waits for the local
catalogue before looking up commanders, oracle ids or pins and never calls live Scryfall.
If startup takes longer than 30 seconds, the list still returns board counts, leaves
card data unresolved and retries on the next read.
Lookups are shared within the batch. Board totals and colours use `DeckTallies`. The list
and detail use the same `DeckLegality` verdict (#945). Detail can resolve a local miss
through Scryfall, so it can have fewer unread copies than the list.
The process caches all three verdict fields together by deck id, `updatedAt`, catalogue
instance and version, and rules version. A deck edit or catalogue rebuild changes the key.
Only decks with every required definition resolved are cached, including Oathbreaker.
An unread row, even with zero copies, gets another lookup on the next read. Restarting
clears the cache. Prices are calculated on every read. These fields are private to the owner's list.

| Method and route | Request and result |
|---|---|
| GET `/api/decks/folders` | Ordered array of `{ id, name }`, including empty folders. |
| POST `/api/decks/folders` | `{ name }` appends a folder and returns it with 201. |
| PUT `/api/decks/folders/{folderId}` | `{ name }` renames in place and returns the folder with 200. |
| PUT `/api/decks/folders/order` | `{ folderIds }` lists all current folder ids once each, up to 100. Returns 204. |
| DELETE `/api/decks/folders/{folderId}` | Returns 204. The decks become unfiled and lose their old ranks, including decks restored later with Undo. |
| POST `/api/decks` or PUT `/api/decks/{deckId}` | Optional `folderId` assigns a folder. Null unfiles. Omission keeps the current folder on PUT. Changing folders clears the deck's old rank. |
| PUT `/api/decks/order` | `{ folderId, seen, deckIds }` saves the complete order of one folder. Omit `folderId` or use null for unfiled decks. Returns 204. |
| POST `/api/decks/{deckId}/duplicate` | No body. Returns `{ id, name, folderId }` with 201 and a Location for the new deck. |
| POST `/api/forum/{postId}/copy` | Signed in. Send `{ copyId }` (1 KiB body limit). Returns `{ id, name, folderId }` with 201, a null `folderId` and a Location for the new deck, or 200 with the copy's current name and folder on retry. |

Names are trimmed, 1–60 UTF-16 units, unique per owner ignoring case (invariant uppercase).
The limit is 100 folders per account. The 409 details are `A folder already has that name.`
and `You can keep up to 100 deck folders.` A stale folder list returns 409
`The folders changed. Reload the list.` Deleting an account erases its folders.

For deck order, send the ids from the last read in `seen` and the same ids exactly once
in the desired order in `deckIds` (up to 10,000 each). Both arrays can be empty for an
empty group. The server checks both in the write transaction. Ranked decks must appear
in `seen` in their saved relative order. Editing an unranked deck between reading and
saving can change its position without invalidating the request. A membership change,
duplicate id or conflicting saved order returns 409 `The decks changed. Reload the list.`
with no partial write. Invalid names and missing or oversized lists return 400 validation
errors. A missing or unowned folder or deck returns 404 `Folder not found` or `Deck not found`.

A duplicate keeps the folder, description, format, commanders, cover, tags, notes and every
card row across all boards, including printing, finish data, language and prices at add.
Copied rows have no physical storage location (`storageLocationId` is null).
The name adds ` (Copy)` within the 200-unit cap, preserving surrogate pairs.
The new deck and rows have fresh ids. The copy starts unpublished, with its own Added
events and no discussion. A failed insert rolls back the entire transaction and returns
409 `The deck could not be copied.`

Any signed-in reader, including the author, can copy a visible post. Generate a nonzero
GUID once per press and reuse it for retries. The account, post and copy id identify one
deck, even on concurrent requests or after unpublishing. A new id makes another copy.
A soft-deleted copy returns 409. A missing or invisible post returns 404 for a new copy.
A deck with more than 1,000 rows returns 409. While the card data loads, a new copy waits up
to 30 seconds, then returns 503 `Card data is still loading. Try again in a minute.` and
stores nothing, because a price at add is never filled in later. The whole copy succeeds or rolls back together.

The unfiled, unpublished deck gets the same name suffix, format, commanders (where the
format has commanders), a cover
allowed by the configured image host and ordered categories (including empty ones)
with fresh ids. It keeps cards, printings, boards, all three finish counts and ordered
category choices. Empty rows are skipped. Language starts at `en`. Boards outside
`main`, `side` and `maybe` map to main. Matching rows merge counts and keep the first ten distinct categories
in source row id order. Prices at add come from the local catalogue now (unknown
printings stay unpriced). No post text, description, notes, tags, condition, purchase
price or currency, original prices, finish metadata, dates or storage locations carry over.

Tests in `DeckLibraryTests` cover the HTTP and OpenAPI contracts and rollback.
`PublishedDeckCopyTests` covers forum copies. `DeckLibraryLockTests` covers simultaneous
copy requests, concurrent folder creation and moves during deletion.
`DeckListTests` covers local prices, query count and legality reuse and invalidation.
`DeckOwnershipEndpointTests` compares the two price totals for a Main-only deck with an unavailable pin.

#### Deck counts and colours (#843)

`GET /api/decks` returns a `DeckDto` per deck. Its `cardCount` counts main-board copies.
`sideboardCount` and `maybeboardCount` count the `side` and `maybe` rows separately.
Every other board belongs to main, including the seeder's `commander` rows. Each row
contributes `quantity + quantityFoil + quantityEtched` once. Designating a commander
adds no copies.

The same three counts appear on forum summaries (including the publish response and
profile lists), forum post detail, commander deck lists and the profile's recently
active rail. Post detail still lists cards from every board.

The deck list, forum summaries and detail, and commander deck lists return
`colorIdentity` as distinct letters in WUBRG order, omitting colourless. In Commander
and Brawl, the colours come from the primary and secondary commanders that resolve.
A resolved colourless commander can therefore give `[]`. When neither resolves, or in
any other format, only main-board rows with copies contribute colours. `DeckTallies`
computes these values on read, so older posts reflect the current deck without republishing.

#### GET /api/decks/{deckId}/ownership (#861)

An authenticated owner can read a saved deck's inventory and buy list. The response carries
`Cache-Control: no-store`. An anonymous request gets 401. An unknown GUID, a collection,
a soft-deleted deck or another user's deck (even one published on the forum) gets 404
ProblemDetails with `detail` equal to `Deck not found`.

The optional query parameter `includeBasicLands` accepts one `true` or `false`, ignoring case,
and defaults to false. A five-character limit and a regular expression validate the string.
Anything else gets a 400 ValidationProblemDetails whose `errors.includeBasicLands` is the fixed
text `includeBasicLands must be true or false.` A blank value reads as not given.

The 200 response is `DeckOwnershipDto` with `deckId`, `cards[]` and `totals`. Each card has
`oracleId`, `name` (`Unknown card` when unresolved), the counts and prices below,
`exactPrintingOwned`, `missingCopies[]`, `locations[]` and `otherDecks[]`. Cards sort by name
(ordinal, ignoring case), then oracle id. An empty deck returns an empty array and zero totals.

- Each oracle id with at least one copy on any board has one row. Add `quantity`,
  `quantityFoil` and `quantityEtched` across printings and languages. `needed` includes every
  board except `maybe`, including main, side and seeded commander rows. Designating a commander
  adds nothing. `maybe` counts the maybeboard separately. A candidate alone has zero need
  and cost.
- `owned` counts the caller's physical copies in all live non-deck collections, including
  trade binders and excluding wishlists, on any board and in any printing, finish or language.
  It can exceed `needed`. Each collection and storage location with copies contributes one
  `locations` entry with `collectionId`, `collectionName`, `storageLocationId`,
  `storageLocationName` and `copies`. Both storage fields are null for unfiled copies.
  Sort by collection name, storage name, collection id and storage id.
- `otherDecks` lists each of the caller's other live decks with copies outside the maybeboard.
  Each entry has `deckId`, `name` and `copies`, ordered by name then id. These copies never
  subtract from inventory or add to the shortfall.
- A land with the Basic supertype gets `assumed = max(0, needed - owned)` unless
  `includeBasicLands=true`. Otherwise `assumed` is zero. Always report
  `missing = max(0, needed - owned - assumed)`.
  `POST /api/wishlist/from-deck/{deckId}` uses this same comparison, including commander rows
  and excluding the maybeboard. Pass the same `includeBasicLands` choice in its JSON body.
- `exactPrintingOwned` is null when no needed row pins a printing. Otherwise it is true only
  when every pinned printing has at least its needed quantity in real inventory, counting
  all finishes together for that printing.

**Pricing and allocation.** Group demand outside the maybeboard by requested Scryfall id
(or null) and finish. Resolve each distinct oracle id and pin once per request with
`ResolveSelectionAsync`, using the default printing for an unpinned row or an unavailable pin.
Use the deck's finish and the same `CollectionFinishData.PriceUsd` rule as the collection
summary. Nonfoil uses `usd`, foil uses `usdFoil` and etched uses `usdEtched`.

1. Cover pinned demand with owned copies of that exact printing and finish.
2. Spend the remaining owned copies once each, including unpinned inventory. Cover unpriced
   copies first, then the most expensive. Break ties by Scryfall id (null first), then
   nonfoil, foil and etched in that order.
3. Assume any remaining basic land shortfall by default. Each remaining purchase appears in
   `missingCopies` with `scryfallId` (the original pin or null), `setCode` and `collectorNumber`
   of the printing used for pricing, `finish`, `copies` and nullable **per-copy** `priceUsd`.
   Sort by set code, collector number, Scryfall id and finish in ordinal string order.

On a card and in `totals`, `priceUsd` covers all needed copies (including assumed lands) and
`missingPriceUsd` covers purchases only. Sum the listed decimal USD amounts, returning null
when every copy in a nonempty group lacks a listing and zero when there are no copies.
`unpricedCopies` and `unpricedMissingCopies` count the gaps in each sum. Totals aggregate
these four fields and `needed`, `maybe`, `owned`, `assumed`, `missing` across all cards.
`totals.unpricedCards` lists names in card order for every card with any unpriced needed copy.

`DeckOwnershipService` reads the deck, inventory with locations and other decks in three
untracked queries in one transaction. Queries are owner-scoped and EF filters deleted
collections. Both related reads restrict oracle ids in SQL. Catalogue resolution follows
the read transaction. `DeckOwnershipEndpointTests` covers the HTTP contract, wishlist parity, access, validation,
ordering, allocation, prices and a command count comparison between
one card and 100 cards with 10,000 inventory rows. `PublicDtoPrivacyTests` keeps the
response off anonymous endpoints.

#### GET /api/collections/{collectionId}/deck-cards
Get all cards from a collection available for deck building.
```http
GET /api/collections/550e8400-e29b-41d4-a716-446655440000/deck-cards
```
**Response**: `CardDto[]` (200 OK)

Returns all cards in the collection with their full details from Scryfall, which can be used to build a deck.

#### PUT /api/decks/{deckId}
Update a deck's metadata. The body is a **merge patch**: send only the fields you are changing.
```http
PUT /api/decks/550e8400-e29b-41d4-a716-446655440000
Content-Type: application/json

{ "name": "Renamed deck" }
```
**Response**: `DeckDetailDto` (200 OK)

- A field **absent** from the body keeps its stored value. Renaming a deck leaves its
  cover, format, commanders, tags and notes alone.
- A field **present as `null`** clears it: `coverUri`, `format`, `commanderOracleId`,
  `secondaryCommanderOracleId`, `folderId`, `notes`. `tags: null` clears the tags, the same as `tags: []`.
- `name` cannot be cleared. Absent keeps it; present as null or blank is a 400 ProblemDetails
  (`Deck name is required`).
- Commanders only exist where the format has them (#129). When the body carries `format`
  (any value, `null` included), a deck whose resulting format is not `commander` (CR 903.3)
  or `brawl` (CR 903.12c, which keeps the Commander partner rules: CR 903.12a, 702.124a)
  loses **both** `commanderOracleId` and `secondaryCommanderOracleId`, whatever else the
  body said. A body without `format` (a rename, a tag or cover edit) never touches the
  commanders, so a deck saved before this rule keeps its stored commander until its format
  is next set. `POST /api/decks` always applies the rule. This is the one rule for every
  screen: the deck list's format modal and the deck detail's format menu both send only the
  format. Oathbreaker is not in the Comprehensive Rules, so it has no commander here.
- The response carries `legality` (below).
- Tags are trimmed, blank tags dropped, each capped at 60 characters and the list at 50.
- Unknown or unowned deck → 404.

`UpdateDeckRequest` is a class, not a positional record, because "absent" and "null" must be
told apart: System.Text.Json only runs a property's `init` accessor when the property is in the
JSON, so each accessor sets a `Has*` flag (`[JsonIgnore]`, never bound or serialised) that
`CollectionService.UpdateDeckAsync` checks before writing. Tests: `DeckUpdatePatchTests`.

#### Deck legality — `DeckDetailDto.legality` and GET /api/decks/{deckId}/legality (#129, #856)

The server reports all violations together. A verdict never blocks a save. GET, POST and PUT
return the verdict on deck detail. The owner can also recheck after a card edit with
`GET /api/decks/{deckId}/legality` (200 with the same verdict). A missing, empty or unknown
format gives `legality: null` on detail and 204 on recheck. A missing or unowned deck gives
404 `Deck not found` on recheck. Format names are exact lowercase strings.

| Format | Card pool key | Deck and card rules |
|---|---|---|
| `commander` | `commander` | Exactly 100 in Main including commanders (CR 903.5a). Commander designation, singleton, colour identity and pairs (CR 903.3–5, 702.124). Side is ignored (CR 903.5e). |
| `brawl` | `standardbrawl` | Standard pool (CR 903.12b). Commander rules with the exceptions in CR 903.12a–e, including exactly 60 in Main with commanders. Side is ignored. |
| `standard`, `pioneer`, `modern`, `legacy`, `vintage`, `pauper`, `historic`, `timeless` | Format name | Constructed decks need at least 60 in Main with no maximum, at most 15 in Side, and up to four copies per English name across both (CR 100.2a, 100.4a, 100.5). No commander or colour checks. |
| `oathbreaker` | `oathbreaker` | Only the card pool in Main and Side. The bundled Comprehensive Rules do not cover Oathbreaker construction, so `isComplete` is false. |

`cardCount` counts Main. `sideboardCount` counts all `side` rows even when the format ignores
Side. The `maybe` board is always excluded. All other board names belong to Main, including
legacy `commander` rows. Counts include nonfoil, foil and etched copies. Unresolved cards
contribute to board sizes only. Deck detail reuses its resolved cards. A standalone recheck
skips loading Maybe and skips card resolution entirely for an unsupported format.

| Issue | Meaning |
|---|---|
| `DeckSize`, `SideboardSize` | Main falls outside `minCards` or `maxCards`, or Side exceeds `sideboardLimit`. A null bound means no check for that bound. |
| `NoCommander`, `CommanderNotInDeck` | No designation, or a designated commander is absent from Main (CR 903.3, 903.5a, 903.12d, 702.124b). |
| `IneligibleCommander` | The single commander fails the front-face rule under “Commander pairs and legality” (CR 903.3, 903.3a, 903.12c). |
| `IncompatiblePair` | The same card was designated twice, a card is ineligible for its role or the partner abilities do not match (CR 702.124). Commander and Brawl report pool violations separately on each card. |
| `NotLegal`, `Banned` | Scryfall's `banned` gives `Banned`. Missing and other nonlegal values give `NotLegal`, except constructed restrictions. Format lists take precedence over card text (CR 100.6, 113.6n). |
| `TooManyCopies` | Singleton in Commander and Brawl (CR 903.5b), four in constructed. Basic lands are exempt. “A deck can have any number of” and “up to N cards named X” modify the limit for that name (CR 101.1, 113.6n). |
| `ColorIdentity` | Compare identity and land types with the combined commander identity (CR 903.5c–d, 702.124c). With no commander, identity is undefined (CR 903.4f). Colourless Brawl commanders allow basic lands of one basic land type (CR 903.12e). The most copies win, with ties broken in WUBRG order. `outsideColors` lists offending colours once each in WUBRG order and is otherwise empty. |
| `Restricted` | A constructed card marked `restricted` has more than one copy across Main and Side. This replaces `TooManyCopies` even when text allows more. |

`checked` lists every rule applied, including those passed, in enum order with deck codes
first. `isLegal` means both violation lists are empty for those checks.

`unreadCopies` counts the copies on the judged boards (Main, plus Side in constructed and
Oathbreaker; never Maybe) that the catalog could not read. `isComplete` is false for Oathbreaker
and whenever `unreadCopies` is above 0. An unread card never makes `isLegal` false, so show a
verdict with `isComplete: false` as partly checked, not as legal. A card's `limit` is null unless it exceeds a copy limit. In constructed and
Oathbreaker, `copies` includes both boards. For example, three copies in Main and two in
Side give one constructed violation.

```json
{
  "isLegal": false,
  "cardCount": 60,
  "minCards": 60,
  "maxCards": null,
  "sideboardCount": 2,
  "sideboardLimit": 15,
  "checked": ["DeckSize", "SideboardSize", "NotLegal", "Banned", "TooManyCopies", "Restricted"],
  "isComplete": true,
  "unreadCopies": 0,
  "issues": [],
  "cards": [
    { "oracleId": "...", "name": "Lightning Bolt", "copies": 5,
      "issues": ["TooManyCopies"], "outsideColors": [], "limit": 4 }
  ]
}
```

`DeckRulesTests` covers the wire contract and read costs. Related tests include
`CommanderDeckLegalityTests`, `DeckLegalityServiceTests`, `DeckLegalityEndpointTests` and
`DeckUpdatePatchTests`.

#### GET /api/decks/{deckId}/export — deck export (#131)
Writes one of the caller's decks as a file other tools read. `format` is `text` (the default),
`arena`, `moxfield`, `mtgo` or `csv`, in any case; anything else is a 400 ProblemDetails
(`Choose text, arena, mtgo, moxfield or csv.`). Owner-only: another user's deck, a deleted deck
(#249, hidden by the query filter) and a collection id are all 404 `Deck not found`. The response
is `no-store`, shares the `collection-query` rate limit with the collection export, and its
`Content-Disposition` names the file after the deck (letters and digits, other runs as one
hyphen, at most 60 characters, `deck` when nothing is left). `DeckExportService` writes every
format; the client only fetches and hands the file over.

**Boards and the commander.** A commander is one copy of its main-board row (CR 903.5a), so
that copy is written in the format's commander place and the rest of the row stays in the deck;
a foil-only or etched-only row gives the commander that finish. Every format carries the main
board and the sideboard. The maybeboard is carried by `text`, `moxfield` and `csv`; Arena and
MTGO have no maybeboard, so those two leave it out and the client says how many cards that is.
Nothing is exported that the deck does not hold: a commander id with no main-board copy writes
no Commander line.

| `format` | File | Syntax | Commander | Source |
|---|---|---|---|---|
| `text` | `<name>.txt` | `N Name` under `Commander`, `Deck`, `Sideboard`, `Maybeboard` headers, a blank line between sections | `Commander` section | The headers `DeckListParser` reads and DECK-01 (#128) names |
| `arena` | `<name>-arena.txt` | `About` / `Name <deck name>`, then `Commander`, `Deck` (always written), `Sideboard`; `N Name`, front face only for a multi-face card | `Commander` section | Wizards, [MTG Arena announcements, 19 Feb 2024](https://magic.wizards.com/en/news/mtg-arena/mtg-arena-announcements-february-19-2024) (About/Name, Deck); [Arena companion article](https://mtgarena-support.wizards.com/hc/en-us/articles/360042359531-MTG-Arena-Mechanic-Spotlight-Companion) (sideboard); real Arena exports name DFCs, adventures and split cards by their front face (`Fable of the Mirror-Breaker (NEO) 141`, `Bonecrusher Giant (ELD) 115`, `Discovery (GRN) 223`) |
| `moxfield` | `<name>-moxfield.txt` | `N Name (SET) number`, one line per finish, `*F*` foil, `*E*` etched; an unpinned row by name only; the same section headers as `text` | `Commander` section | Printing text (`N Name (SET) number`, e.g. ManaBox's import guide) with the `*F*`/`*E*` finish markers deck importers document |
| `mtgo` | `<name>.dek` | MTGO's XML: `<Deck>` with `NetDeckID`/`PreconstructedDeckID` 0 and one `<Cards CatID Quantity Sideboard Name />` per row, CRLF; named from Scryfall's `layout` (#262; `CardDefinition.Layout`, a reversible printing's from its face): `split` as `Refuse/Cooperate`, except a Room, which keeps its spaces (`Unholy Annex // Ritual Chamber`); every other layout (`transform`, `modal_dfc`, `adventure`, `flip`, …) by its front face | `Sideboard="true"` | Real MTGO `.dek` files (CatID, Quantity, Sideboard, Name; `Refuse/Cooperate`, `Dead/Gone`, `Murderous Rider`, `Nezumi Shortfang`, `Kessig Prowler`, `Riverglide Pathway` in magefree/mage `testdeck.dek`); a Room has the layout `split`, and its spelling comes from MTGO's published deck lists (`Unholy Annex // Ritual Chamber` beside `Wear/Tear`), not from a saved `.dek`; no source was found for `prepare`, which follows the front-face rule; CatID is Scryfall's `mtgo_id`, "also known as the Catalog ID"; see "MTGO CatID" below; MTGO keeps a Commander deck's commander in the sideboard |
| `csv` | `<name>.csv` | `quantity,name,board,setCode,collectorNumber,finish,scryfallId,oracleId,categories`, one row per row and finish, board `commander`/`main`/`side`/`maybe`, set and number blank when unpinned. Category names are separated by ` \| ` with the main one first, blank for none. | `board` = `commander` | RFC 4180. Every field goes through `CsvCell`, the same quoting and formula guard (`=`, `+`, `-`, `@`, and a leading `'` so the guard reverses) as the collection export |

**MTGO CatID (#272).** A row takes the `mtgo_id` of its own printing. Most paper-only printings have
none, so the row then takes the id of another printing of the same oracle card, from the local
`default_cards.json`: the first paper printing in the usual order (`UsualPrinting.Order`) that has
one, else the newest digital printing that has one (`ICardLookup.GetLocalMtgoId`). 0 is left for a
card with no MTGO printing. What MTGO does with a 0 row is unknown: nobody has tried the import.

**Re-import.** All five exports can be uploaded. Text and Arena preserve names and counts.
Printing text and CSV also retain printings and finishes. Arena and MTGO omit Maybeboard.
MTGO writes commanders as sideboard cards with no distinguishing flag. They return on Sideboard.
A positive CatID selects a printing by its MTGO id, which can be another printing than the deck's.
An id of one of the card's digital printings gives the usual paper printing and reports nothing:
no printing list offers a digital one (#1273). If the deck had a picked printing, that printing is
lost on export and import through a `.dek`, and the person is not told, because the file cannot show
which printing the deck had. Zero
carries no printing information.
MTGO combines finishes. The deck importer does not rebuild categories from CSV.

#### Deck import — POST /api/decks/import and /api/decks/import/file (#28, #128)

Both authenticated routes create a new deck for the caller. POST JSON to `/api/decks/import`
with `text`, optional `name` (200 characters) and optional game `format` (40 characters).
A legacy `url` (up to 2,048 characters) is ignored alongside text. Sent alone it returns 400
with `Paste the list or choose a file. Importing from a web address was removed.`

POST multipart/form-data to `/api/decks/import/file` with part `file` and optional query
parameters `name` and `format` under the same limits. The extension selects plain text
(`.txt` or no extension), `.csv` or MTGO XML (`.dek`), ignoring case. Files use the same
reader and request size as collection preview. XML prohibits DTDs and external resolution,
limits the document to 2,097,152 characters and rejects depth above 8 (root at 0).
Malformed XML returns 400 with `The file is not a valid MTGO deck.`

A nonblank request name wins, including the literal `Imported Deck`. Otherwise the first
`Name …` in Arena's About section supplies up to 200 characters, then the default is
`Imported Deck`. The client should omit a blank name. A commander or a Commander heading implies
Commander format when no game format is given. A given `format` is read in any case and stored in
lower case; a blank one counts as none. Only `commander` and `brawl` decks take commanders: under
any other given format each marked card is added to the main board and reported as
`commanderNotAllowed`.

Text accepts Commander/Commanders, Deck/Main/Mainboard, Sideboard, Maybeboard/Considering and
Companion with optional counts and colons. A heading may follow `//` (`//Sideboard`); any other
`//` or `#` line is a comment. Type headings (Battles included) keep the current board. A blank
ends About; it ends Commander and Companion only after the section has a card. Only two headerless groups of counted `N Name (SET) number` lines separated
by a blank imply the old Arena sideboard, and only when the second holds 15 copies or fewer
(CR 100.4a); a larger second group stays in the main deck. Three or more groups, or a given
`commander` or `brawl` format, make no guess. Every line the guess moves is added and reported as
`sideboardGuess`. `SB:` overrides just one line.
Where the whole of `Name (Word)` with no collector number is a card's name in the bulk catalogue
(`Hazmat Suit (Used)`), the parenthesis is not read as a set code.
A positive MTGO CatID of a foil object matches no printing id here and is reported as
`printingFallback`.
`*CMDR*` and `[Commander]` mark individual commanders. The first two distinct resolved
commanders have main-board copies. Further commanders stay as ordinary main-board cards.
CSV reads the deck export or the collection header layouts below, including a board column.

| Bound | Value | Past it |
|---|---|---|
| `text` card lines (blank lines are free) | 400 (`[MaxLines]`) | 400 ValidationProblemDetails, `errors.Text`: `Text is limited to 400 lines.` |
| `text` characters | 50,000 | 400 ValidationProblemDetails |
| File | 2 MB plus 16 KB for the multipart envelope, 5,000 card rows | 413 for file or body size, 400 for excess rows or malformed multipart, 408 for stalled uploads |
| Copies summed over eligible lines before lookup | 1,000 (`DeckImportService.MaxCopies`), checked before the deck is created | 400 ProblemDetails, `A deck import is limited to 1,000 cards.` |
| Imports per user | 5 a minute (`import` policy, #65) | 429 with `Retry-After` |
| Live Scryfall lookups per import | `DeckImport:LiveLookupsPerImport`, default 10 (0 = bulk catalogue only) | name reported in `unresolvedCards` |
| Live Scryfall lookups, all imports together | `DeckImport:LiveLookupsPerMinute`, default 60 (`DeckImportLookupBudget`) | name reported in `unresolvedCards` |

The 200 answer keeps `deck`, `cardsResolved` (added lines), `cardsTotal` (including skips)
and `unresolvedCards` (skipped lines). Comments, headings and blanks do not count.
Each entry in `issues` gives `line` (1-based physical start), `text` (first 200 characters
of that source line) and a fixed `reason`. One line can have several issues.
The optional `suggestion` (string or null) is the full name returned by a live lookup
when it differs from the requested card or face. The line stays `unmatched` and is
listed in `unresolvedCards`. No copies of the suggestion are added (#1120).

| Reason | Result |
|---|---|
| `printingUnavailable` | Added without a printing: the line names one (set, number, Scryfall id or MTGO id) and printings could not be checked. A line that names only the card is added the same way and reports nothing. |
| `finishUnchecked` | Skipped: printings could not be checked, and the catalogue card lacks the line's finish. |
| `printingFallback` | The search succeeded but the requested printing was absent (a CatID of the card's own digital printing is not reported). Try the default printing for the name. |
| `extraCommander` | Added without commander designation. |
| `companion` | Skipped until decks have a companion slot. |
| `quantity` | Skipped an invalid count or more than 99 copies. |
| `finish` | Skipped an unknown or unavailable finish. |
| `board` | Skipped an unknown CSV board. |
| `sideboardGuess` | Added to the sideboard by the two-group guess; not in `unresolvedCards`. |
| `commanderNotAllowed` | Added to the main board; the given format has no commander. |
| `unmatched` | Not added. No matching name within the lookup budget. |
| `invalid` | Unreadable row, missing name without a usable pin, name over 200 characters or invalid CSV data. |

The local Scryfall id takes precedence. Otherwise set and collector number select the printing
within the named card, using the collection rules. When several printings match, or the
requested one does not exist (`printingFallback`), the usual printing with the line's finish wins.
A line that names no finish asks for nonfoil. With none, the usual printing is used, and an omitted
finish then takes the first it has in nonfoil, foil, etched order. An explicit finish the chosen
printing lacks skips the line. Text marks foil `*F*` and etched `*E*`.

Names resolve against the bulk catalogue first (`GetLocalByNameAsync`). A whole name
takes precedence over a face. Local and live matches accept a whole name or any one face,
ignoring case, accents and straight versus curly quotes. One or two slashes separate
faces, with or without spaces. The catalogue also accepts a leading sequence of faces.
A face that two or more cards print, front ("Start") or back ("Soul Tether"), names none
of them; an exact whole name still wins. A slash inside a face ("SP//dr") does not split it.
Non-cards such as tokens, emblems and art cards are never added or suggested. A type line
with the word `Token` also excludes Role tokens with the `flip` layout (#1123).
The blank in "_____ Goblin" is part of the name, and
a name typed without it gets neither the card nor a suggestion. Other printed names (Godzilla
for Zilortha) are not accepted; the real name is suggested.
The live answer is judged on letters and digits alone, so punctuation and spacing do not
count there: "Krenko Mob Boss", "Urzas Saga" and "Fire Ice" are added. This needs a live
lookup, so it spends the allowance and the binder does not do it. Where those letters and
digits fit two or more catalogue cards ("Waste-Land": Wasteland or Waste Land), neither is
added and the live card is the suggestion.
A name with no letter or digit requires an exact whole name in the catalogue and spends
neither allowance. For other names only a miss may use the live API, and only while both
allowances have a lookup left; a lookup is never waited for, so an import does not queue behind
another. Every live call in the process shares `ScryfallService`'s single slot at 110 ms a call.
A matching card the catalogue lacks costs one more live call for its printings, so
sixty lookups a minute is at most 120 calls, about 13 seconds of that slot's minute, however many
users import at once. The request's `CancellationToken` reaches the loop, the catalogue and live
lookups and every database write: a client that disconnects stops the import at the next line,
before it takes another lookup from the shared allowance.
Name and printing resolution finishes before the write transaction begins. Lines of the same card,
printing, language and board merge into one row in memory. The deck, its rows, one card event per
line and one Import history entry are written in a single save with no reads, so the SQLite write
lock is held for inserts only (two statements a line) and the response read. The response reads the saved rows with the prepared catalogue data.
A failure or cancellation before commit leaves no deck.

The live-API cache keyed by name holds at most `ScryfallCache:MaxNameEntries` (default 5,000)
names in memory and as many files in `card-cache/by-name`; when either is full it is emptied
before the next name is kept. The folder is listed once at start and then counted as lookups
write to it, so a cache miss lists the folder only when it is full and is being emptied. A file
that cannot be deleted stays and is counted, and does not stop the others from going. Names are free text, so before this every distinct junk name
stayed in memory for the life of the process. Tests: `DeckImportBoundsTests`,
`ScryfallNameCacheTests`.

**Import failures (#66).** The importer uses typed exceptions and the common ProblemDetails
handler. Tests cover file parsing and rollback (`DeckImportFileTests`), upload boundaries
(`RequestBodyLimitTests`, `ReadFormFirstTests`), caller isolation and URL refusal
(`ControllerErrorEndpointTests`), lookup timing and history (`DeckHistoryTests`).

#### CSV collection import — POST /api/collections/{collectionId}/import (#116)
Imports a text list or a collection CSV exported from this app (the full CSV export), ManaBox,
Moxfield, Archidekt or TCGplayer.
The server reads the uploaded file only. It never calls those services. There are two steps:

1. `POST .../import/preview` (multipart, field `file`; optional `?source=csv|manabox|moxfield|archidekt|tcgplayer|text`,
   otherwise a first card line that starts with a count makes it a text list (below) and, failing
   that, the header row tells the source) reads the file and writes nothing. An empty file is a 400
   `Choose a file to import.`. The response,
   `CollectionImportPreviewDto`, carries every row with its file line and a status:
   `matched` (one printing), `ambiguous` (the card is known, the row does not name one printing;
   up to 12 `candidates`), `unmatched` (no single card by that name or its printings failed to load) or `invalid` (`reason` says why:
   a quantity outside 1–9,999, an unknown finish or language, a column count that is not the
   header's, a quote that never closes). One bad row never fails the file.
   Each matched printing and each candidate on an ambiguous row includes `owned` counts
   (`nonfoil`, `foil`, `etched`) for that printing, language and board in this collection (#371).
   Missing rows count as zero. Invalid and unmatched rows have no counts. The counts describe the
   collection at preview time, before applying any lines. Sum kept lines by finish to replace
   the stated quantities and leave other finishes alone. A row whose finish is not given (see "Finishes
   per printing") has `finishAssumed: true` even if a location error replaces its reason.
2. `POST .../import` with `{ lines: [{ scryfallId, language, finish, quantity, condition?, board?, purchasePrice?, currency?, tags?, notes?, location?, seen? }] }` is the
   rows the user kept, each pinned to a printing (the client fills in its choices for ambiguous
   and unmatched rows). Lines for one printing and language are summed per finish.

To retry rows whose printings did not load (#1140), the client sends the same file to preview
again and keeps the reader's choices; each retry counts against the `import` rate limit below.

**Finishes per printing (#651).** Once a Scryfall id or a name lookup resolves one printing,
preview checks any finish the file names against that printing. An unsupported finish makes
the row `invalid` with the add route's reason
(`This printing doesn't come in nonfoil.`, `This printing doesn't come in foil.` or
`This printing doesn't come in etched.`). It contributes no match, copies or new location.

A finish is **not given** by a text line without a marker or `finish=` field, and by every row
of a CSV that has no finish column at all (`finish` in the full CSV, `Foil` for ManaBox and
Moxfield, `Finish` for Archidekt, `Printing` for TCGplayer). Preview then sets
`finishAssumed: true` and picks the first finish the matched printing supports in this order —
`nonfoil`, `foil`, `etched`. A blank cell in a column that is there is not "not given": it is
`nonfoil` (the full CSV refuses it, as its export always writes one). The row's `finish`
applies to the whole quantity. The match's `owned` still shows all three counts before import.

On an ambiguous row the candidates are only printings that have the row's finish, filtered
before the 12-candidate cap. A finish that was not given is the first of `nonfoil`, `foil`,
`etched` that any of those printings has. A finish none of them has makes the row `invalid`,
and the reason says what was looked for: `No matching printing comes in etched.`,
`No printing in that set has this collector number, and none in that set comes in etched.` or
`No printing in that set, and no other printing comes in etched.` A row that names no set gets
`No printing has this collector number, and none comes in etched.` A card with no listed
printings stays `ambiguous` with no candidates. An unmatched row keeps `nonfoil`. As on add, null `Finishes`
is not checked (such a candidate is kept, and the default stays `nonfoil`). An empty list
allows no finish. The Scryfall reader supplies `["nonfoil"]` when the source lists no known
finish.

Commit checks every submitted finish, including manual choices (the client's "Fix name"
builds its own candidates) and lines without `seen`. A mismatch returns 400 ProblemDetails
naming the card from the catalogue (`Sol Ring (PFDN 1) doesn't come in nonfoil.`) before
writing any cards, locations or Undo entry. Commit never substitutes a different finish.

**Every refused line at once (#1023, #1070).** Commit checks all lines before it refuses. Two kinds
of line are collected: a finish the printing does not come in (`reason` `finish`), and a finish new
to a row whose own tags are more than 20, with no tags on any line for that finish (`reason` `tags`;
every line of that printing, language, board and finish is listed). The 400 carries two
ProblemDetails extensions: `refusedLines`, one entry per refused line in request order
(`index`, the line's position in `lines` from 0; `scryfallId`; `finish`, the one refused;
`finishes`, those the printing has, which may be empty; `reason`), and `refusedLineCount`, the total.
The list stops at 500 entries (`CollectionImportLimits.MaxRefusedLines`); the count does not. With
one refused line `detail` is that line's sentence (the one above, or `Lightning Bolt has 21 tags, and
a new foil finish takes at most 20. Remove some with the Remove tag bulk action first.`). With more
it reads `2 lines can't be imported. First: Sol Ring (PFDN 1) doesn't come in nonfoil.`

```json
{"status":400,"title":"Invalid request","detail":"2 lines can't be imported. First: Wastes (CMM 1056) doesn't come in etched.",
 "refusedLines":[{"index":0,"scryfallId":"2585d250-1cce-431c-a9d1-a3adce9d70cd","finish":"etched","finishes":["nonfoil"],"reason":"finish"},
                 {"index":2,"scryfallId":"120e2b4b-afc7-4bf0-a09f-568e08f6bd8f","finish":"nonfoil","finishes":["foil"],"reason":"finish"}],
 "refusedLineCount":2}
```

Only those two checks are collected. A printing that is not in the catalogue, more than 9,999
copies, the file's own tags joining past 20, a note past its cap and the 409 for counts that changed
since the preview still answer at the first one found, without these extensions; all but the 409
answer instead of the list even when an earlier line is refused. The list comes before the 409.

**Exports that do not round-trip.** Any export, not only one of counts saved before #633, can
hold a finish the printing does not come in (a deck's cards moved into a collection are not
checked, for example), and full CSV and text write every owned finish. The TCGplayer export
also writes etched copies as `Foil`, so an etched-only printing comes back `invalid`. Skip
such a row to keep the existing copies untouched, or correct the printing or finish before
importing. The server cannot distinguish an exported count from a new request to set that
finish.

**Checking the preview (#962).** Copy the chosen match or candidate's `owned` into each kept
line as `"seen":{"nonfoil":4,"foil":2,"etched":1}`. Include all three counts, even for a new
row (all zeroes). The server checks every supplied snapshot against the same pre-import state
for that printing, language and board inside the Undo transaction. A change to any finish,
including one the file omits, rejects the entire file with 409 (`Preview the file again.`).
Preview again before retrying a checked import that changed counts. Older clients and manually
resolved lines without `owned` can omit `seen`. A row with no snapshot keeps the previous
unchecked behavior. The server stores no previews.

**All CSV and text sources set totals.** Each printing, language and finish the lines name is
**set** to the lines' total on the line's board (main unless the full CSV names one); the finishes and cards the file does not name are
left alone. Importing the same file again changes nothing (`unchanged` in the result counts those
rows). A new row gets today's price-at-add; a condition in the file sets that finish's condition.
An unpinned row for the same card is not adopted; the import creates a pinned row beside it.
The whole commit is one transaction. A line whose printing is not in the catalogue fails the whole
commit with 400, and nothing is written.

**Undo.** The commit answers with the Undo headers (`X-Compleat-Undo-Kind: import`). The offer lasts
one hour, like an add, and covers every card the lines named. Undo puts them back as they were, and
it is refused with 409 if any of them changed after the import.

| Bound | Value | Past it |
|---|---|---|
| File size | 2 MB (`CollectionImportLimits.MaxFileBytes`, 2,097,152 bytes) of file. The preview's own `[RequestSizeLimit]` is 2 MB plus 16 KB for the multipart envelope (`MaxPreviewBodyBytes`), so a file of exactly 2 MB is read; the global 2 MB body cap (#67) alone refused one a few hundred bytes under it | 413 `Request too large` either way: `The file is larger than 2 MB. Split it and import each part.` from the service, or `The request body is too large.` from Kestrel past the body limit (`[ReadFormFirst]` stops the form reader from turning that into a 400). A body that stalls is a 408 and a malformed multipart body a 400, each with a fixed detail |
| Card rows in a file | 5,000 | 400 `A file can have at most 5,000 card rows. Split it and import each part.` |
| Lines in a commit | 1–5,000 (`[MaxLength]`), each `quantity` 1–9,999, `finish` nonfoil/foil/etched, `condition` NM/LP/MP/HP/DMG or null, `board` main/side/maybe, `purchasePrice` 0–21,474,836.47, `currency` 3 characters, `tags` at most 20 of 64 characters, `notes` at most 4,000 characters | 400 ValidationProblemDetails |
| Copies of one finish of one printing | 9,999 | 400 |
| Preview and commit per user | the `import` policy (5 a minute, shared with deck import) | 429 with `Retry-After` |

**The app's own full CSV (#338)** is told from its header by the `oracleId` and `unpinned` columns,
which no other app writes. That rule runs before the other apps' rules, because header names are
compared without case and the full CSV's `finish` column would otherwise pass Archidekt's `Finish`
test (it did: every `nonfoil` row came back invalid). Its source is `csv`. It reads `scryfallId`,
`name`, `setCode`, `collectorNumber`, `quantity`, `finish` (only `nonfoil`, `foil` or `etched`, the
app's own spellings), `language` (Scryfall codes, through the same language table as the other sources) and `condition` (the
app's own NM/LP/MP/HP/DMG). An unpinned row has no `scryfallId`, set or number, so its name finds it.
For supported finishes it also reads what the owner recorded, including `board`
(main/side/maybe), `purchasePrice` and `currency`, `tags` (split on `;`) and `notes`. The preview row
carries them (`board`, `purchasePrice`, `currency`, `tags`, `notes`) and a commit line sends them
back. Each has the add and edit cap (price 0–21,474,836.47, a three-letter currency, 20 tags of 64
characters, a 4,000-character note); a cell past its cap makes the row invalid with the reason. The
export (`CsvCell`) puts one `'` in front of text whose first non-space character is `=`, `+`, `-`,
`@` or `'`, and the import takes exactly one `'` off a notes or tags cell when the rest, trimmed,
starts with one of those five. So `-from a trade` exports as `'-from a trade`, a note `'-dash`
exports as `''-dash`, and both come back as written. **Known limit:** a file exported before this
rule did not guard a leading `'`, so a real note or first tag that starts with `'=`, `'+`, `'-` or
`'@` in such a file loses its `'` on import. Other sources' price and tag columns are not read.
On commit, lines group by printing, language **and board**, and a row is created on its line's board.
Price, currency and tags a line states **set** that finish's value, as the condition does; an empty
cell keeps the row's own. Price and date at add stay the import's own.

**Several lines for one finish (#1055).** Their tags join, by the rule for merged tags (trimmed,
one of each ignoring case in the first spelling, sorted); the joined list then replaces the
finish's own. Condition, price and currency stay as first given. Past 20 tags:

- Preview marks the line that would pass 20 `invalid`, with its line number and
  `With the lines above, this card would have more than 20 <finish> tags. Remove some from this line.`
  Only `matched` rows are checked, as an ambiguous row has no printing yet. A skipped line also
  drops its copies from the total, like any other invalid line.
- Commit checks again, for lines the preview could not (an ambiguous row resolved by hand): a 400
  `<card name> would have more than 20 <finish> tags in this file. Edit the file to remove some, then import again.`
  and nothing is written. A commit line carries no file line number.

**A new finish with no tags in the file (#1057).** On a row whose own list is past 20, preview
marks each line of that finish `invalid` when no line states tags for it (a line awaiting its
printing counts for every candidate it offers, #1069), with the commit's sentence: `<card name> has 30 tags, and a new <finish> finish takes at most 20. Remove some with the
Remove tag bulk action first.`

**Exporting a list past 20 (#1057).** The export writes every tag. Its line is `invalid` in preview,
with the line number and `The line has 22 tags, and a card takes at most 20. Remove 2 and import again.`
Skipping the line leaves the existing copies and their tags alone. A line with no tags leaves a
list past 20 as it is. Tests: `DeckCardEditTests.LongTags`.

A commit line's tags are
stored as the metadata path stores them (trimmed, no blanks, no case-insensitive duplicates,
sorted; `CollectionMetadataService.NormalizeTags`), and the full CSV's notes cell is read with its
leading and trailing spaces, as the edit path keeps a note as typed (#359). Notes are one per card
(#121): the full CSV writes the card's note on each finish line, and the lines' notes join the row's
note by the line rule (see "Card notes" under the transfer semantics), so the same note on two finish
lines is kept once, only the new lines of a different one are added, and committing the same file
again adds nothing. A commit that would take a joined note past 4,000 characters is a 400 naming the
card and writes nothing. Tests: `CollectionExportPresetTests`
(export, preview, commit, compare every row, then commit again unchanged) and
`CollectionImportFormatTests` (each owner column, its bounds, the formula guard, and an export ->
import round trip of notes and tags that start with `'`).

**Matching** uses local names and ids (#28). If a known card lacks a printing index entry,
preview can request its printings live. Each import searches once per oracle id, including
failed searches. A new request can retry. Failure leaves the row `unmatched` with its
`oracleId`, `reasonCode: "printingUnavailable"` (the deck import issue code) and the reason
"Printings didn't load. Try again." The usual assumed-finish note can follow. Every other
row has `reasonCode: null`, including an unknown or shared name, a wrong set, a confirmed
empty printing list and any invalid row. Other cards still match.
First the `Scryfall ID` column (ManaBox, Archidekt, and this app's full CSV and
text exports), then the name with the set code (or set name) and collector number. The catalogue holds
English printings, so a row in another language falls through to the name, set and number and keeps
its own `language`.

**Digital printings (#529).** The Scryfall id is the stable key of a round trip, so every English
printing resolves by it, digital ones included: an Alchemy card such as Mine Security (`yeoe`), an
MTGO-only printing of a paper card such as Palinchron in Vintage Masters (`vma`) or a Magic Online promo
(`prm`). A collection can hold one (the add route accepts any printing's id, and goes to the live API
only for an id the catalogue lacks), so its own export imports back to the same printing, set name
included. A digital printing is
found by id alone: names, card search, the suggestion candidate pools, printing lists and the set
list stay paper, so a row that names one only by
name, set and number is ambiguous, and a digital-only card's name finds nothing. The bulk catalogue
used to drop every entry Scryfall marks `digital`, which also dropped about a thousand paper cards
whose `oracle_cards` entry is a digital printing (Palinchron, Wyluli Wolf): those now join the
catalogue on their usual paper printing and are found by name like any other card. This is the first
entry of the card's printing list (see #1174 below). A card whose only paper
printing is a promo (Windseeker Centaur's HarperPrism promo) joins on that promo. Scryfall's data
has no Alchemy rebalanced (`A-`) cards any more, so none needs a rule of its own. Tests:
`DigitalPrintingCatalogTests`. TCGplayer's
`Simple Name` is preferred over `Name`, which can carry a variant tag such as `(Borderless)`, and its
`LIST` set code is Scryfall's `plst`. ManaBox grades condition on the European scale (excellent →
LP, good and light_played → MP, played → HP, poor → DMG). Moxfield writes `Good (Lightly Played)` for
LP and `Played` for MP. Binder preview uses the same indexed local name and face matches as
deck import (#1120). A miss is `unmatched` without a live name lookup or suggestion.
For a shared face, `reason` asks for the full card name (#1123).
Columns are found by header name,
case-insensitively, never by position. Cell text never reaches a log line or a cache key; the log
gets counts only. The reader (`CsvFile`) handles quoted fields with commas, doubled quotes and line
breaks, CRLF, LF and CR line ends, blank lines and a byte order mark.

Tests: `CsvFileTests`, `CollectionImportFormatTests`, `CollectionImportServiceTests` (one sample export per
source in `tests/MtgEngine.Api.Tests/Fixtures/collection-import`), `CollectionImportEndpointTests`.

**Import sheet (#371).** The client accepts TXT and CSV files. Leave File format
on Find out from the file for automatic detection, or choose Text list (TXT) for a text export
or TCGplayer Mass Entry file. Preview import shows the detected format and explains that each
listed finish replaces its current count. Other finishes stay unchanged. Ready to import shows
each displayed match's reason, including a missing finish. When the API supplies `finishAssumed`,
the summary counts ready rows with an assumed finish, including those beyond the first 100.
Choosing or skipping a printing updates that count. Invalid rows never contribute.

**Copy counts (#371, proposed).** Expand Copy counts to compare Now with After for each
printing, language and board in this collection. The comparison adds repeated lines for
each finish before replacing its count. A finish with more than 9,999 incoming copies
blocks import until you change a choice or correct the file. The section opens automatically
for eight groups or fewer. Above 100 groups, use the range selector.

Choosing a printing, correcting a card name or skipping a choice updates the comparison.
The preview provides the current counts for matches and candidates. After a manual name
correction, the client requests this collection's rows for that card and checks the exact
printing, language and board. An empty result means zero copies. If the lookup fails, the
sheet shows “Counts unavailable” and still allows the correction. The comparison reflects
the preview at the time it was read. Import still uses the collection's current rows.

**Text lists (#322).** The preview also reads a text list, source `text`: asked for with
`?source=text`, or chosen when no source is named and the first card-bearing line starts with a count
(`4 ` or `4x `), which no CSV header does. A list of bare names needs `?source=text`. `CollectionTextList`
reads it line by line; blank lines, `//` and `#` comments and the deck section headers (`Sideboard`,
`Creatures:`) are skipped. The card part of each line goes through `DeckListLine`, the one line grammar
the deck import also uses: an optional count, the name, an optional printing — `(SET) number` from a
deck line or `[SET] number` from TCGplayer Mass Entry (two to six characters, so `[Commander]` stays a
marker) — and an optional `*F*` foil or `*E*` etched marker. The app's own `text` export adds
` | key=value` fields after the card (`scryfallId`, `finish`, `language`, `board`, `condition`,
`purchasePriceCents`, `currency`, `notes`, `tags`; `unpinned` is ignored). The export always writes
`notes` and then `tags` last, and either can hold ` | key=` text of its own, so the note runs from the
first ` | notes=` to the last ` | tags=` and the tags to the end of the line; only the part before the
note is read as fields. A note `trade | board=side` comes back as that note, not as the side board.
A hand-written line that puts `tags=` before `notes=` is invalid (`The line has a field this app does not read.`). Each line is then laid out as a full CSV row and read
by `CollectionImportFormat`, so a text line has exactly the CSV rules: quantity 1–9,999, finish,
language through the one language table (#121), board, price, tags and note. A line it cannot use —
an unknown ` | key=` field, a bad count, finish or language — is an `invalid` row in the preview with
the reason, beside the rows it can use. A line without a `*F*`/`*E*` marker or `finish=` field
(including every Mass Entry line) uses the finish rule above. Its `reason` says
`Finish not given; counted as regular.` for nonfoil (#633, #634),
`Finish not given; counted as foil.` or `Finish not given; counted as etched.`.
An ambiguous or unmatched row appends the regular note to its own reason. An invalid row
shows only its error. The file is decoded as UTF-8 unless a byte order mark names another
encoding, so a UTF-16 list (Notepad's "Unicode") reads too; the read buffer is sized to the file. A line with no printing is
matched by name: one printing matches, more than one is `ambiguous`. The 2 MB and 5,000-row caps are
the CSV's (a body longer than its declared length is refused too), and an empty list is a 400
`The list has no card lines.` The fixed line grammar uses non-backtracking patterns with no wall-clock
deadline. A line with no card name is an `invalid` row with `The line names no card.`
For supported finishes the `text` export reads back to the same printing, finish, quantity,
language, condition and owned fields (its note is one line, as it was written); the
`tcgplayer-mass-entry` export (`N Name [SET] number`, `text/plain`, `collection-tcgplayer-mass-entry.txt`,
an unpinned row by name alone) writes one line per printing, summing its finishes and boards, and reads
back to the same printing and total when the printing resolves and has a supported finish.
The import assumes English and the first available finish because a Mass Entry line carries
no finish, language or condition.
**Known limit, warned:** 4 nonfoil and 2 foil export as `6 Name [SET] n`;
imported back into the same collection that sets nonfoil to 6 and leaves foil at 2, so 8 copies. The
export limits (`tcgplayer-mass-entry` entry) warn before the file is made, and the preview row says the
finish was not given. Tests: `CollectionTextImportTests`,
`DeckListParserTests` (the line grammar).

### AI build plan and the catalogue (#195)

A plan holds only what applying it accepts, so both read the local catalogue.

- Planning: the commander must be in the catalogue. A card or printing that only the live API
  knows counts as `unknown-card` in `skippedByReason`, and a substitute fills the slot.
- Applying: every card resolves by its ids before anything is written. One that does not is a
  400, `Card N of the plan is not in the catalogue.` (N counts from 1), and nothing changes.
- Printing: `any` keeps a pin or uses the usual printing. A price limit keeps a playable pin
  within the limit or takes the cheapest playable catalogue printing that fits. If none
  fits, the card is skipped as `above-price-ceiling`; basic lands are kept without a printing.
- While the catalogue loads, planning, applying and building answer 503
  `Card data is still loading. Try again in a minute.` They answer the same, before any model
  call, while cards or printings are missing (#1007).
- A bulk file is cut or damaged when it gives no cards, its last line does not parse, more than
  1% of its rows are unreadable, or it is a broken array file. It never replaces a catalogue
  already loaded; with none, what could be read is loaded and counts as incomplete. Fewer
  unreadable rows are skipped, their count is logged, and the file counts as whole.
- A new card file that gives under 95% of the loaded cards is refused as well (#1034): the loaded
  catalogue stays and each refusal logs an error with both counts.
- A download over a file already there waits in `<file>.tmp` until a load has read it (#1039). It
  takes the file's place only when it is whole and holds at least 95% of the entries (cards in
  `oracle_cards.json`, printings in `default_cards.json`) of the last accepted version, whose count
  is kept in `<file>.count`. So a restart after a refusal still has every card. A `.tmp` left by a
  crash is not read. A file with too few entries is not fetched again until a newer version.
- To accept a much smaller file, move the old one out of the bulk-data folder and restart the API.
  The 95% share for printings is an assumption; only the card counts were measured.
- A file in place that is only partly readable holds a download to what it still gives. One taken
  under 95% of the recorded count logs an error with both counts (#1049).
- A file in place that cannot be read refuses nothing: when it gives no entries, the download is
  taken, even a damaged one (which is then fetched once more). A refused version is then fetched
  once more too, and is taken only when it is whole (#1049).
- When a file is in use and the download cannot take its place, the files in place are read and the
  waiting `.tmp` is tried again at the next checks without a new download. The other file's
  download is still taken.
- A record or refused download held by another program does not stop the refresh. A refused `.tmp`
  that cannot be deleted stays until the next download overwrites it. An unreadable version record
  means one more download for each start of the API. A `.tmp` that is held when a download needs it
  gets the quick checks below, and does not use up the extra fetch of a cut download (#1247).
- A download that is cut or damaged never replaces the file already on disk. The same
  `updated_at` is fetched once more for either fault (kept in `<file>.refetched` and, for a
  refused download, `<file>.refused`, so across a restart too), then a newer version is waited
  for.
- After a load that did not read both files in full, or that was refused for too few cards,
  Scryfall is checked again after 1, 2, 4, 8, 16 and then every 30 minutes. The same files are not
  parsed twice.
- `last-refresh` beside the files holds when both were last seen to be what Scryfall publishes and
  were read whole (#62). `/health/ready` reports it as `lastRefreshedAt`. One in the future counts as never. A refresh that failed or
  refused a download leaves it as it was, even though the old cards still work.
- A catalogue with no cards is never ready. Once the first load has ended, live lookups stop
  waiting for it and go to Scryfall; catalogue-only features still answer 503.

### Not found and undo across the collection and deck endpoints (#66)

`CollectionService` and `CollectionReadService` throw `ResourceNotFoundException` for an unknown or
unowned collection, deck or card row (`Collection not found`, `Deck not found`, `Collection card
not found`), and the handler answers 404. `POST /api/collections/{id}/rows` for a collection that is
not the caller's was a bare 500 before this, because nothing caught the `KeyNotFoundException` it
threw. A 404 from a `ResourceNotFoundException` is written by `AiExceptionHandler` and carries the
framework's ProblemDetails fields (`type`, `title` "Not found", `status`, `traceId`) plus `detail`
and `instance`, as `application/problem+json`. A plain `NotFound()` from a controller, such as
`GET /api/collections/{unknown}`, is still the framework's bare "Not Found" with no `detail`;
making the two shapes the same is #256.

The undo offer for every undoable change (a card added, edited, removed or moved; a collection or
deck deleted; a merge) is built by `UndoableCollectionChanges`, which decides which collections
and oracle ids the snapshot covers and the `X-Compleat-Undo-Kind`; the controllers only turn the
offer into headers (`CollectionUndoHeaders.Apply`).

## Key Features

### 1. Multi-Collection Support
Users can create multiple collections to organize cards by:
- Format (Modern, Standard, Commander, etc.)
- Purpose (Main deck, sideboard, cube, etc.)
- Set/Edition
- Custom categories

### 2. Ownership Tracking
Each collection card tracks:
- How many copies are owned
- Whether they're foil
- Custom notes (e.g., condition, source, intended use)

### 3. Automatic Card Details
When cards are added or retrieved, the system automatically fetches and displays:
- Full card artwork (multiple sizes)
- Mana costs and color identity
- Power/Toughness for creatures
- Loyalty for planeswalkers
- Oracle text and abilities
- Artist and set information

### 4. Deck Building Foundation
The `GetAvailableCardsForDeckAsync` method returns all cards from a collection, enabling:
- Deck building UI to show available cards
- Quantity checking before adding to deck
- Full card details for reference

### 5. Timeline Tracking
Collections and collection cards track:
- Creation time
- Last update time
- When cards were added to collection

### GET /api/cards/{oracleId}/printings (#1135)

Returns 200 with a `PrintingDto[]`. Clients default to the first entry and should keep the
order supplied. A local index miss triggers a live lookup.

**Usual printing (#1174, #1173).** Among English paper printings, prefer playable copies
(no gold border, oversized card or memorabilia set), then copies outside promos and promo
sets, then plain copies (not borderless, a showcase or extended-art frame, a bonus sheet or a
novelty box set), then non-reversible copies, then copies that come in nonfoil. Within each group the
newest set wins unless a printing with a positive USD price in any finish is available from that set or
up to two calendar years earlier. In that case take the newest such priced printing. Ties use set code and
collector number (99 before 100). A special edition can still win when it is all there is.

The catalogue orders each card's printings once per load. Every place that picks a printing
when none was chosen reads that order: the printing list, the browse rows, AI builds, both
imports, suggestions, mana tuning and the scan's fallback. A copy of an average deck does not:
its rows are added without a printing. An explicit set
limits the choice to that set. Latest-set browse and suggestions use the newest matching set
and prefer its normal variant. A chosen printing supplies its own images, art crop, artist,
flavour text, rarity, collector number, finishes and prices. Missing fields stay absent.

**Lookups and rows without a pin do not move.** A card looked up by name or oracle id is still
the oracle file's record, and one that file names by a digital printing is still its newest
paper printing. A binder or deck row with no chosen printing is shown and valued on that, as
before, and the daily recorder keeps a price line for it and for the usual printing. A client
that charts the first of the printing list for such a row shows the usual printing's line, not
the row's own. No stored pin, acquisition price or price history changes.

**Rarity in card search (#1177).** Without a set, search shows and filters the usual
printing, falling back to the card record when no printing is available. Repeated `s:`
codes are alternatives. A card qualifies if any printing in those sets has a requested
rarity. The row shows the newest matching set (set code breaks ties) and its preferred
matching variant. A `-r:` term drops the whole card if any eligible printing has that
rarity, so `s:abc r:mythic -r:rare` leaves out a card printed in `abc` at both. Without a
set only the usual printing is eligible. Search counts a card once before paging. The
by-name lookup's fallback still shows the card's record. `GET /api/explore/search`
follows this only with `kind=card`; `kind=commander`, the default, shows the record.

With a rarity filter a set picker entry counts exactly the cards a search of that set
alone keeps: same text (name, subtype, oracle text) and same other filters. An `s:` typed
into the query is not applied by the picker. A set is listed when that count is above
zero, or when the typed word names the set and it holds a card passing the other filters
and the rarity; such a set can show 0, so that it can still be found by name. Without a
rarity filter the picker lists and counts as before: the whole set.

A confirmed upstream 404 returns 200 with `[]`. A failed lookup, including a rate limit,
timeout or connection failure, returns 502 ProblemDetails with `detail` "Printings didn't load. Try again."
`GET /api/cards/{oracleId}/rulings` returns 502 with `detail` "Rulings didn't load. Try again." when the
rulings, or the search for the printing id they are asked for by, fail and no stored copy exists.
Retry the same request. A failed lookup supplies no cached list.

A rulings answer is used only when it is an object with a `data` array, each entry is an object, and
its `source`, `published_at` and `comment` are text, null or absent (#1138). Any other answer is a
failed lookup: it is not stored, and an older good copy is served if there is one. A stored copy that
fails the same check is read as missing.

The card lookups (by oracle id, name and printing id) follow the same rule (#1142). A card answer is
refused when it has no usable oracle id, name or type line, when its printing id is not the one asked
for, or when a list or price field is present with the wrong JSON type. An absent optional field is fine.

**Reversible printings (#1142).** Scryfall's `reversible_card` rows (Secret Lair and some box promos)
carry `oracle_id`, `type_line`, `cmc`, colours and pictures on their faces only. Each is a printing of
its card, not a card of its own: the oracle id is the one all faces agree on, and the name is the
faces' name ("Propaganda", not "Propaganda // Propaganda"), so decks count it with the regular copies.
The printed name still finds the card (import, by-name). It has its own id, set, number, finishes and
prices and sorts behind otherwise comparable regular printings.

### Finishes per printing (#633)

`PrintingDto.Finishes` (`GET /api/cards/{oracleId}/printings`) and `CardDto.Finishes` (every card in every response; the finishes of the printing the card
describes) list the finishes a printing comes in: `nonfoil`, `foil`, `etched`, always in that
order (`CollectionFinishData.Finishes`), never empty.

- **Source.** Scryfall's `finishes` print field: "An array of computer-readable flags that
  indicate if this card can come in foil, nonfoil, or etched finishes" (Array, not nullable;
  scryfall.com/docs/api/cards, Print Fields, read 2026-12-20). The 117,646 English entries of
  the 2026-12-16 `default_cards.json` all carry it, with only those three values.
- **Reading it.** `PrintingFinishReader` keeps the known values in the app's order. A value the
  app does not know is dropped and logged once per index build (and once per process for the
  live Scryfall fallback) at Information, with the first printing that had it. A printing with
  no known finish says `["nonfoil"]` and logs one warning. The bulk index reads every printing
  through one reader in the `default_cards.json` pass; the oracle pass reads silently, since
  each of its printings is also in that file.
- **Domain.** `CardDefinition.Finishes` carries them, and `CardParser.WithPrinting` replaces them
  wholesale with the pinned printing's, as it does prices. It is null for a definition that was
  not read from a Scryfall printing; such a card maps to `["nonfoil"]` and no write is checked
  against it.
- **Writes.** Collection import checks each line (#651). The add and update routes refuse
  a finish the printing does not have (see
  `POST /api/collections/{collectionId}/cards` and `PUT .../cards/{cardId}` above), except in a
  deck.
- **Caches.** The deck suggestions cache stores `CardDto`s, so its version moved to
  `judge-suggestions-v26`.

Tests: `PrintingFinishesTests` (three real printings: Wastes CMM 1056 nonfoil, Sol Ring PFDN 1
foil, Omo M3C 149 etched; the order, an unknown value, missing and null data, the live fallback,
the 400 on add and update, legacy counts left alone, re-pins, adds with no known printing, a deck
add left unchecked). `CollectionTextImportTests` covers Mass Entry round trips.
`CollectionImportEndpointTests` checks all three assumed finish messages, commits the previewed
counts and covers explicit finishes and an older export.

### 6. Price Tracking
Scryfall publishes prices daily (USD from TCGplayer, EUR from Cardmarket, tix from
Cardhoarder), which the app surfaces three ways:

- **Current prices per printing** — `CardDto.Prices` and `PrintingDto.Prices`
  (`CardPricesDto`: `usd`, `usdFoil`, `usdEtched`, `eur`, `eurFoil`, `tix`, plus
  `tcgplayerId`/`cardmarketId`/`mtgoId` for building listing links). Null means "no
  listing for that finish", never zero.
- **Price at acquisition** — `CollectionCard.PriceUsdAtAdd` / `PriceUsdFoilAtAdd`,
  captured once when the row is created and never rewritten, so the client can show
  what a copy cost then against what it costs now.
- **Daily history** — `CardPriceSnapshots` (one row per printing per day, unique on
  `(ScryfallId, CapturedAt)`), written by `PriceSnapshotWorker` for every printing that
  appears in a collection. Scryfall exposes no historical endpoint, so the days before a
  printing was first owned, and days the server was off, come from the price backfill
  below. Read it via:

```http
GET /api/cards/printings/{scryfallId}/price-history?days=90
```
**Response**: `PricePointDto[]` — `{ date, usd, usdFoil, usdEtched, eur, eurFoil, tix }`,
oldest first. Each finish has its own price: an etched copy reads `usdEtched` and a
Cardmarket foil reads `eurFoil`. Until #118 the snapshot stored both but the response dropped
them, so etched and EUR foil copies had no history. Test: `PriceHistoryFinishTests` (a real
Scryfall printing from the bulk file, through the snapshot worker and the real pipeline).

`CacheCleanupWorker` prunes snapshots past five years, the largest window the endpoint
serves.

- **Collection value over time (#118)** — `CollectionValueSnapshots` (one row per collection
  per day, unique on `(CollectionId, CapturedAt)`): `ValueUsd` and `PricedCopies`, written by
  `CollectionValueSnapshotWorker` (every six hours, idempotent, so a day is recorded once).
  The value is the one the collection header shows: `CollectionReadSummary` over the whole
  collection, each copy at its own finish's USD price, unpriced copies left out. Decks are not
  valued. Days before the worker first saw a collection, and days it missed, are worked out by
  the price backfill below. Read it via:

```http
GET /api/collections/{collectionId}/value-history?days=90
```
**Response**: `CollectionValuePointDto[]` — `{ date, valueUsd, pricedCopies }`, oldest first,
covering the last `days` days including today. `days` is 1–365 (`[Range]`, 400 outside it;
the service clamps again). A day that was neither recorded nor filled later has no point. `no-store`.

Owner-only, because money is never public: another user's collection, a deck, a deleted
collection or an unknown id is 404 (`ResourceNotFoundException`). A query filter hides a
hidden collection's series with it, the foreign key cascades so the purge and account deletion
remove it, and the worker deletes rows older than 365 days in the same pass. The worker saves
each collection's row on its own (#332): a collection deleted mid-pass, or one whose read fails,
is logged as a warning and skipped, gets no row (so the next six-hourly pass retries it) and is
not counted as recorded; every other collection is still snapshotted. When every collection
that still exists fails (#349) the pass logs one Error with the count; a collection that reads as
gone (hard-deleted mid-pass) is not a failure and is left out of that comparison. Cancellation
still stops the pass.
`PublicDtoPrivacyTests` lists `CollectionValuePointDto`, `CollectionValuation` and the names
`ValueUsd`, `PricedCopies`, `Valuation` as private, so no anonymous response can carry them.
Tests: `CollectionValueHistoryTests` (valuation, once a day, decks and deleted collections,
retention, windows, owner guard, purge cascade), `CollectionValueHistoryEndpointTests`.

- **Price backfill (#765)** — `PriceBackfillWorker` (`Services/PriceHistory`) fills past days of
  both tables from [MTGJSON](https://mtgjson.com), which publishes 90 days of prices for every
  printing in one file. It is the source of past prices only: current prices stay Scryfall's.
  - **When.** Every 15 minutes it looks for owned printings with a day to fill, in the database
    only. It downloads when there is one, asks for a newer file at most every 16 hours, and with
    the file's ETag, so an unchanged file is not sent again. Cards added in between are read from
    the copy on disk: there is never a download per card. After a failure it logs an Error and
    waits an hour. Startup never waits for it.
  - **Which prices.** TCGplayer retail → `usd`, `usdFoil`, `usdEtched`; Cardmarket retail → `eur`,
    `eurFoil`; Cardhoarder → `tix` (the file labels it USD). These are Scryfall's own sellers. The
    others in the file would put a step in the line. On 2026-12-21, 93% of USD and 99% of EUR
    prices equalled Scryfall's to the cent, and the rest leaned neither way.
  - **Never overwrites.** Both writers insert with `ON CONFLICT DO NOTHING` through
    `PriceSnapshotStore`, so the first row of a day stays. Today is left to the recorder.
    `CardPriceSnapshots.Source` says where a row came from (`Scryfall` 0, `Mtgjson` 1).
  - **Gaps stay gaps.** A day without a price in the file gets no row. The whole of 2026-10-14
    is missing there.
  - **Collection values.** A value pass is due after each import and each new UTC day. It waits for
    at least one Scryfall recorder row dated today. A card missing from the file may get its first
    price today, revealing that yesterday's value would be too low. The worker checks for missing
    days since the collection was made (90 at most). After the file's build date, it checks
    only days with at least one Scryfall price row. It replays `CollectionCardEvent`s (`CopyHistory`)
    to value the copies held at the end of each UTC day at that day's prices. It skips a day when
    - the events do not add up to the cards held now (only days since the last change are known),
    - a card's printing changed while the board held several others (the event names only the new
      one),
    - a card is older than the card history itself (the days before the first event), or
    - copies without a price that day were worth over 2% of the rest. Estimate that gap for each
      finish at its latest earlier price, looking back a week before the first day being filled.
      If none is known, use its first later price, including today's. A finish with no known price
      adds nothing to the gap. Only prices from the day itself count towards the value and copy count.
  - **On disk.** The two files (about 170 MB) and `progress.json` sit in `price-history` in
    `Data:Directory`, or else beside the app. Progress keeps one snapshot ID from the last import that added prices and, at every
    save, one from the newest day across all sources. If a database restore removes either row,
    the worker checks all owned printings again. Older progress files keep their coverage and
    gain the second ID on the next save.
    Deleting progress costs another pass. Missing downloads are fetched again when needed.
  - **Settings** (`PriceBackfill`, checked at boot): `Enabled` (`PriceBackfill__Enabled=false`
    turns it off), `BaseUrl`, `Directory`, `MaxDownloadMegabytes`.

  Tests: `PriceBackfillTests`, `CollectionValueBackfillTests`, `PriceBackfillEndpointTests`, over
  entries cut from the real file in `Fixtures/mtgjson`.

  MTGJSON is under the MIT licence, whose notice covers the stored prices and those fixtures:

  > Copyright © 2018 – Present, Zach Halpern
  >
  > Permission is hereby granted, free of charge, to any person obtaining a copy of this software
  > and associated documentation files (the "Software"), to deal in the Software without
  > restriction, including without limitation the rights to use, copy, modify, merge, publish,
  > distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the
  > Software is furnished to do so, subject to the following conditions:
  >
  > The above copyright notice and this permission notice shall be included in all copies or
  > substantial portions of the Software.
  >
  > THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING
  > BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
  > NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM,
  > DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
  > OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

### 7. Card History

Every change a user makes to a card is recorded as an append-only `CollectionCardEvent`,
which backs the **History tab** in the client's card modal.

```http
GET /api/cards/{oracleId}/history?limit=100
```
**Response**: `CardHistoryEntryDto[]` — newest first, capped at `CardHistoryService.MaxLimit`
(500). Scoped to the caller: this is *their* activity with the card, not the card's.

`eventType` serializes as its name, never an ordinal (global `JsonStringEnumConverter`):

| `eventType` | Written when |
|---|---|
| `Added` | A new row was created for the card |
| `QuantityChanged` | Copies were added to or taken off an existing row (sign says which) |
| `PrintingChanged` | The row was re-pinned to a different printing |
| `Removed` | The row was deleted — including when its whole collection or deck was |
| `MovedOut` / `MovedIn` | The two halves of a move or merge, each naming the other end |

**Recording rules**
- Events are staged onto the same `SaveChangesAsync` as the change they describe, so the
  log cannot drift from the data. The one exception is the add path, which saves a second
  time: increments run as `ExecuteUpdate` and bypass the change tracker, so the resulting
  copy counts are only knowable after the post-write row read.
- `UserId`, `CollectionName` and `IsDeck` are **denormalised onto the event**, and the
  table has **no foreign key to `Collections`**. That is deliberate — a cascade would
  delete the history along with the collection, and "which deck did I pull this out of"
  is exactly the question the tab exists to answer. Names are the values as they read at
  the time; renaming a collection later does not rewrite its past events.
- A notes-only edit records nothing — nothing about the card itself moved.
- An in-place deck edit that only changes the board records no copy event. Restore
  replaces the rows and records the loss and gain by board (see Deck history). A split or fold records
  the loss and gain on the two rows (`Removed` or `Added` for a row that disappears or
  appears, otherwise `QuantityChanged`). A re-pin records `PrintingChanged` on the survivor.
- `SetCode`/`PriceUsd` are only populated where the server already had the card definition
  in hand (the add path). Resolving them on every event would put a Scryfall lookup inside
  merge loops that already iterate hundreds of rows. Null means "not recorded".
- **There is no backfill.** A `CollectionCard` row knows only its current state, so history
  exists from the day this shipped. An empty tab on a long-owned card is correct.

### Public deck rows (anonymous readers)

`GET /api/forum/{postId}` is `[AllowAnonymous]`, so its cards are `PublicDeckCardDto`, not
`CollectionCardDto`. Until issue #24 it returned the owner's full row to anyone, which
published their notes, tags, condition, language, `addedAt`, `priceUsd*AtAdd` and
`finishData[*].priceAtAdd`. A public row is the deck list and nothing else:

| Field | Why it is public |
|---|---|
| `id` | Opaque row id, used only as a stable list key |
| `oracleId`, `scryfallId` | Which card, and which printing the deck shows |
| `quantity`, `quantityFoil`, `quantityEtched` | Copies per finish — counts are public |
| `board` | main / side / maybe |
| `categoryIds` | Ordered category ids for this row. The post's `categories` gives the public names in deck order. |
| `cardDetails` | Catalog `CardDto` (art, text, current Scryfall prices) — the same for every reader |

Notes, tags, condition, language, acquisition date and every price-at-add (row and finish)
stay on the owner endpoints. `DomainMapper.ToPublicDto` is the one mapping; owner reads keep
`DomainMapper.ToDto`. `CardDto` no longer has the always-empty `ownerId` it used to carry, and
the post and its comments name their author by `authorUsername` only — the user GUID is not
needed to route to `/u/{username}`. Copying a published deck therefore copies cards,
printings, finishes and boards, never the author's notes.
`GET /api/forum/{postId}` gives `deckCoverUri` only when the cover is one a new deck may store
(HTTPS on the Scryfall image host), so a copy of an older deck gets no cover instead of a 400.

Two tests hold the line: `PublicSurfacePrivacyTests` serialises every anonymous deck/card read
(forum list and detail, public profile, comment history, commander pages) over a seeded deck
full of private data and searches the JSON; `PublicDtoPrivacyTests` walks the type graph of
every anonymous action (any verb) and fails on a private property name, an owner DTO, or an
untyped result it cannot see into.

## Service Implementation Details

### Audited mutation and read boundaries

All collection/deck deletion paths, including a merge that deletes its source, hide
published posts and comments with the deck in the same transaction; Undo brings them
back and the purge removes them (see "Delete is undoable"). Because deleting a published
deck takes its discussion with it, the deck list row (`GET /api/decks`, `DeckDto`) carries
`isPublished` so the client's delete confirmation can say so before anything is sent. Adopting an unspecified
printing adds nonfoil, foil and etched quantities consistently. Bulk moves preload
destination rows once and match on Oracle ID, printing, board and language.

AI refinement uses `ReplaceCardCopiesAsync`: one outgoing main-board copy becomes
one incoming copy in one transaction. Other copies/printings remain, and neither
commander can be swapped out. A failure rolls back both inventory and history.

Paged collection reads share a bounded snapshot cache (50,000 rows total, one-minute
expiry), keyed by owner, collection update time and catalog version. Each request
still verifies ownership; mutations and catalog reloads invalidate the read key.
This avoids resolving the entire collection again for every page while preserving
whole-collection filtering, ordering and valuation. The first read after invalidation
still builds the complete read snapshot.

### CollectionService

Handles all business logic:
- **Collection Management**: CRUD operations with user isolation
- **Card Management**: Add, update, remove cards from collections
- **Quantity Handling**: Automatically increments quantity when adding duplicate cards
- **Foil Tracking**: Marks a collection card as foil if any copy is foil
- **Scryfall Integration**: Automatically fetches and caches card details
- **User Isolation**: All operations verify user ownership

### Key Methods

Every method takes the request's `CancellationToken` and passes it to its EF queries, saves
and card lookups (#68). The token is **required** on `ICollectionReader`/`ICollectionService`:
a call through the interface that omits it does not compile, including inside the undo
runner's lambdas in `UndoableCollectionChanges`, where CA2016 cannot see it. (The concrete
`CollectionService` still defaults it for direct callers in tests; #281 removes that.)

How it is checked:
- `ArchitectureTests` fails on a service method or a controller action that takes no token.
- `DatabaseCancellationTests` covers the collection, deck, forum and commander-stats routes
  one by one. For each, it holds the first SQL command of the read or write until the
  request's token fires, then shows that a cancelled write stored nothing. It checks the
  first command only; a later command in the same request is covered by the compiler and
  CA2016, not by the test.
- Writes that run inside the undo runner (delete, edit and remove card, add, move, merge)
  also roll back as a unit: the runner's transaction takes the token.

```csharp
// Collections
Task<CollectionDto[]> GetUserCollectionsAsync(string userId, CancellationToken ct)
Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct)
Task<string[]> GetOwnedOracleIdsAsync(string userId, CancellationToken ct)
Task<CollectionDetailDto> CreateCollectionAsync(string userId, CreateCollectionRequest request, CancellationToken ct)
Task<CollectionDetailDto> UpdateCollectionAsync(Guid collectionId, string userId, UpdateCollectionRequest request, CancellationToken ct)
Task<bool> DeleteCollectionAsync(Guid collectionId, string userId, CancellationToken ct)

// Collection Cards
Task<(CollectionCardDto Card, bool Created)> AddCardToCollectionAsync(Guid collectionId, string userId, AddCardToCollectionRequest request, CancellationToken ct)
Task<Func<Task<CardUpdateDto>>> PrepareUpdateAsync(Guid collectionId, Guid cardId, string userId, UpdateCollectionCardRequest request, CancellationToken ct)
Task<Func<Task<DeckBulkResultDto>>> PrepareDeckEditAsync(Guid deckId, string userId, DeckBulkRequest request, CancellationToken ct)
Task<bool> RemoveCardFromCollectionAsync(Guid collectionId, Guid cardId, string userId, SeenCollectionCard? seen, CancellationToken ct)
Task<bool> ReplaceCardCopiesAsync(Guid deckId, string userId, string outOracleId, AddCardToCollectionRequest incoming, CancellationToken ct)
Task<Func<Task<MoveCardResultDto>>> PrepareMoveAsync(Guid collectionId, Guid cardId, string userId, MoveCardRequest request, CancellationToken ct)
Task<MoveCardsResultDto> MoveCardsAsync(Guid collectionId, string userId, MoveCardsRequest request, CancellationToken ct)
Task<MergeCollectionsResultDto> MergeCollectionsAsync(Guid targetCollectionId, string userId, MergeCollectionsRequest request, CancellationToken ct)

// Decks
Task<DeckDto[]> GetUserDecksAsync(string userId, CancellationToken ct)
Task<DeckDetailDto?> GetDeckAsync(Guid deckId, string userId, CancellationToken ct)
Task<DeckDetailDto> CreateDeckAsync(string userId, CreateDeckRequest request, CancellationToken ct)
Task<DeckDetailDto> UpdateDeckAsync(Guid deckId, string userId, UpdateDeckRequest request, CancellationToken ct)
Task<bool> DeleteDeckAsync(Guid deckId, string userId, CancellationToken ct)
Task<DeckLegalityDto?> GetDeckLegalityAsync(Guid deckId, string userId, CancellationToken ct)
```

### CardHistoryService

Owns the `CollectionCardEvent` trail. `CollectionService` depends on it and calls
`Record(...)` from every mutation path; the read side backs the card modal's History tab.

```csharp
// Staged onto the caller's SaveChangesAsync — this does not save on its own.
void Record(Collection collection, CollectionCard card, CollectionCardEventType eventType,
            int quantityDelta, int quantityFoilDelta, int quantityAfter, int quantityFoilAfter,
            Collection? counterpart = null, string? setCode = null, decimal? priceUsd = null)

Task<CardHistoryEntryDto[]> GetForCardAsync(string userId, string oracleId, int limit, CancellationToken ct)
```

Copy counts are passed explicitly rather than read off the entity, because on a removal the
entity still holds the copies it is about to lose.

## Database Configuration

The DbContext is configured with:
- **SQLite** for development/simple deployments
- **Relationships**: Collections have many CollectionCards (cascade delete)
- `IX_Collections_CommanderOracleId` indexes only non-null `CommanderOracleId` values. EF emits a bare `IsDeck` predicate, so SQLite cannot use it as a leading search key.
- **Constraints**:
  - Unique index on `(CollectionId, ScryfallId, Board)` — this only constrains rows that
    **pin a printing**. SQLite treats NULLs as distinct, so it silently permitted any
    number of duplicate *unpinned* rows for one card, and unpinned rows are the majority
    (decks rarely pin a printing). A card could therefore occupy several rows in one
    collection, rendering as duplicate tiles with its count split between them.
  - A filtered companion index `IX_CollectionCards_Unpinned_Unique` on
    `(CollectionId, OracleId, Board) WHERE ScryfallId IS NULL` closes that hole. The
    `UnpinnedRowUniqueness` migration folds pre-existing duplicates into their earliest
    row (summing quantities, keeping the oldest `AddedAt`/price-at-add) before creating it.
  - Required fields: UserId, Name, OracleId, Quantity, IsFoil
  - Max lengths: UserId (256), Name (256), Description (1000), OracleId (256), Notes (1000)
- **Timestamps**: CreatedAt and UpdatedAt automatically tracked
- **All `DateTime`s are UTC, and say so on the wire.** SQLite has no date type, so values
  round-trip through TEXT and materialize as `Unspecified`; serialized that way they reach
  the client with no trailing `Z`, and **JavaScript reads a bare date-time as local**. For a
  browser at UTC-5 that put every timestamp five hours in the future — the card modal's
  History tab read "just now" for five hours, and `addedAt` displayed the UTC clock time as
  if it were local. A convention in `MtgEngineDbContext.ConfigureConventions` converts every
  `DateTime`/`DateTime?` on read, so no endpoint has to remember to. It is CLR-type
  preserving, so it needs no migration.
  - One consequence worth knowing: a value that is a *calendar day* rather than an instant
    (`CardPriceSnapshot.CapturedAt`, stamped at UTC midnight) must be **rendered in UTC**, or
    every point west of UTC lands on the previous day's label. See `formatDay` in the
    client's `utils/price-chart.ts`. Instants (`addedAt`, `publishedAt`, history
    `createdAt`) should render in local time as normal.

### Migrations

Initial migration includes:
- Collections table
- CollectionCards table
- All constraints and indexes

To apply migrations:
```bash
cd MtgEngine.Api
dotnet ef database update
```

## Future Enhancements

Potential features to build on this foundation:

### 1. Deck Management
- Save deck lists associated with collections
- Track deck composition and statistics
- Export/import deck lists (JSON, DeckBox format)
- Calculate mana curve, type distribution, etc.

### 2. Advanced Filtering
- Search cards by name, mana cost, type, etc.
- Filter collections by card properties
- Find gaps in collections (missing staples)

### 3. Statistics & Analytics
- ~~Collection value tracking~~ — shipped, see "Price Tracking" above (#118)
- ~~Format legality checking~~ — see "Deck legality" above (#129, #856)
- Deck statistics (curve, coverage, etc.)
- Collection insights (format representation, etc.)

### 4. Trading & Sharing
- Share collection views with other users
- Trade cards between users
- ~~Wishlist functionality~~ — wishlist and trade-binder kinds shipped, see "Wishlist and trade binders" above (#119)

### 5. Integration Features
- ~~Import from external sources~~ — CSV import from ManaBox, Moxfield, Archidekt and TCGplayer shipped, see "CSV collection import" above
- ~~Price tracking integration~~ — shipped, see "Price Tracking" above
- Bulk card entry
- Barcode scanning

### 6. Authentication
- Replace `DefaultUserId` with proper JWT/Identity integration
- Multi-tenant support
- User preferences

## Testing

The feature includes proper:
- Entity Framework model configuration
- Service layer abstraction with interfaces
- Dependency injection integration
- Error handling (typed service exceptions mapped by `AiExceptionHandler`, validation)
- User isolation checks on all operations

## Configuration

### appsettings.json

The database is SQLite, and only SQLite. `ConnectionStrings:Default` chooses its file; without it
the file is `mtgengine.db` in `Data:Directory`, or else in the folder the API is started from. See
"Configuration" in `README.md`.

```json
{
  "ConnectionStrings": {
    "Default": "Data Source=/data/mtgengine.db"
  }
}
```

## Security Notes

⚠️ **TODO: Replace `DefaultUserId` with proper authentication**

Current implementation uses a hardcoded user ID. Before production:
1. Implement ASP.NET Core Identity or JWT authentication
2. Extract userId from HttpContext.User claims
3. Add authorization filters to controller
4. Validate user ownership on every operation

```csharp
// Example fix:
private string GetUserId() => User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
    ?? throw new UnauthorizedAccessException("User not authenticated");
```

## Conclusion

The Card Collection feature provides a solid foundation for building a complete MTG collection management system, with:
- ✅ Full CRUD operations
- ✅ User isolation
- ✅ Scryfall integration
- ✅ Deck building foundation
- ✅ Type-safe API
- ✅ EF Core database
- ✅ Proper service abstractions

You can now extend this with deck management, advanced filtering, statistics, and other features!

## Compleat collection metadata and bulk Undo port (2026-10-20)

The current model stores regular Quantity and QuantityFoil separately; the older IsFoil examples above are historical. CollectionCard now also stores Language (default en), Condition (NM/LP/MP/HP/DMG or unset), private PurchasePrice/PurchaseCurrency and TagsJson. The printing uniqueness keys include language for both pinned and unpinned cards. Existing rows migrate to en and an empty tag list. Moves retain language and metadata; folded rows follow "What a fold keeps" above.

Owner-only GET/PUT /api/collections/{id}/cards/{rowId}/metadata serves purchase details. Purchase fields are deliberately absent from `CollectionCardDto`; public deck/forum readers do not receive that DTO at all (see "Public deck rows (anonymous readers)" above). POST /api/collections/{id}/cards/bulk accepts 1–500 row ids and tag/untag/condition/remove. It validates ownership and every selected row before committing the whole edit. The result includes a persisted owner-scoped UndoToken and a five-second expiry; POST /api/collections/undo/{token} restores only the selected rows after comparing the exact post-edit fingerprint. Newer edits cause 409 instead of being overwritten, unrelated rows remain unchanged, and undo is single-use. Removed/restored copies append history entries. A background worker deletes expired undo records.

The collection card sheet exposes owned details alongside personal notes. Select mode exposes Edit selected, with all four bulk actions and Undo.

**Editing owned copies (#121, #374).** In [mtg-client#98](https://github.com/Djester808/mtg-client/pull/98),
open Owned details, pick the finish, then use Language of these copies to choose the language
by name. The separate picker beside the art sets the language for adding or removing copies.
Each tag has its own remove button. The counter shows how many tags the finish has out of 20.
At 20, remove one to make room for another. More than 20 can be visible: the language cleanup
and a move inside a deck have no cap, and the row's own tag list joins without a limit.

**Lists past 20 (#1057).** A step that adds no tag is not refused for one: a bulk condition
change, a bulk untag, and a bulk tag the finish and the row already hold all work. A bulk tag that
would take a finish past 20 is a 400 `<card name> would have more than 20 <finish> tags. Remove some
first.`, and one that would take the row's own list past 20 is a 400
`<card name> has 20 tags, and a card takes at most 20. Remove some with the Remove tag bulk action first.`

**A new finish** starts from the row's own list. **In a collection** it is never given one past 20:
an add, a card edit or an import that states no tags for it is a 400 and writes nothing,
`<card name> has 30 tags, and a new foil finish takes at most 20. Remove some with the Remove tag
bulk action first.` Refusing was chosen over taking the first 20, which would leave tags out without
telling the owner. **In a deck** an add or a card edit is not refused: a deck has no tag editor, so
the new finish takes the whole list, as a move inside the deck keeps every tag.

**Tags preserved by a language merge (#377).** A metadata PUT naming an owned finish can keep
its existing tags or remove some even when more than 20 remain. Above 20, each tag must already
belong to that finish after trimming and case-insensitive comparison. A replacement, an increase
or reuse of another finish's allowance returns 400. The saved count becomes the next limit
until it reaches 20. The 64-character per-tag limit and the 20-tag limit for ordinary edits,
legacy whole-row saves and imports still apply.

The API change shipped in [#385](https://github.com/Djester808/MtgEngine/pull/385).
Since [mtg-client#102](https://github.com/Djester808/mtg-client/pull/102), players can save
without removing any tags, or save after a partial trim. For example, with 22 tags,
they can keep all 22 or save 21. Adding a new tag still requires reducing the list to 19.

**Finish controls at larger text sizes (#384).** The [layout shipped in mtg-client#100](https://github.com/Djester808/mtg-client/pull/100)
keeps Normal, Foil and Etched inside the art column. The add and remove groups wrap when
the labels no longer fit, leaving the details and Save button clear. The deck modal keeps
its single add and remove buttons. Check both hosts at 320, 375 and 1280 px with 100% and
160% text. Verify that labels and focus outlines stay visible and touch targets are at least
44 px. The [prototype](https://github.com/Djester808/MtgEngine/issues/384#issuecomment-7754844562)
shows the expected wrapping. With the printings carousel open, the
[desktop layout](https://github.com/Djester808/MtgEngine/issues/384#issuecomment-7755332197)
keeps the main art at least 150 px tall and lets the art column scroll vertically when
space is tight. On phones the sheet still handles scrolling.

## Storage locations (#122)

A user keeps a list of places their physical cards live (a box, a binder, a shelf): `StorageLocation` (`Id`, `UserId`, `Name` up to 64 characters, `CreatedAt`), unique on `(UserId, Name)` with SQLite `NOCASE`, so "Box A" and "box a" are one location. `NOCASE` folds the letters A to Z only: "Ä box" and "ä box" are two locations, and every in-memory match (import, preview) uses the same rule (`StorageLocationNames.Comparer`). A user keeps at most **200** locations (`StorageLocation.MaxPerUser`). A card row names at most one through the nullable `CollectionCard.StorageLocationId` (foreign key `ON DELETE SET NULL`, indexed). Migration `StorageLocations`.

| Endpoint | Behaviour |
|---|---|
| `GET /api/storage-locations` | The caller's locations, by name: `StorageLocationDto[]` (`id`, `name`) |
| `POST /api/storage-locations` `{ name }` | Trims the name. 201 with the new location; **200 with the existing one** when the caller already has that name in any case, so a retried create makes nothing new. A create past the 200th is **409** `You can keep up to 200 storage locations.` (a name the caller already has still answers 200). A concurrent create of the same name answers with the winner's row |
| `PUT /api/storage-locations/{id}` `{ name }` | Renames. Renaming to its own name is a no-op; another of the caller's locations with that name is 409 |
| `GET /api/storage-locations/{id}/usage` | `StorageLocationUsageDto` (`cards`): copies of every finish (`Quantity + QuantityFoil + QuantityEtched`) on the caller's rows in that location, in collections that are not deleted. The client reads it when the user asks to delete, so the confirm can say how many cards lose the location (#440). Unknown or another user's id is 404 |
| `DELETE /api/storage-locations/{id}` | 204. In one transaction: bumps `UpdatedAt` on every collection with a row in that location (the page cache is keyed on it), clears the location on those rows (`ExecuteUpdate`, hidden collections included), deletes the location (`ExecuteDelete`). Unknown or another user's id is 404 |

`name` is `[Required, StringLength(64, MinimumLength = 1)]`; a name that is blank once trimmed is 400.

Creation checks for an existing name and enforces the 200-location limit inside one SQLite write transaction. Two simultaneous requests cannot both claim the last slot. Deleting an account also deletes all its storage locations, including empty boxes. Grouping keeps distinct names such as “Ä” and “ä” in separate, contiguous groups.

**On card rows.** `CollectionCardDto.storageLocationId` carries the id only; the client maps ids to names from the list, so renaming a location never makes a cached page stale. Every path that points a row at a location first checks the location is the caller's (`StorageLocationService.EnsureOwnedAsync`), else 404 and nothing is written.
- Add (`POST .../cards`, also the scanner's path): `storageLocationId` files the row there, **also when the copies fold into an existing row**, so a scanner session files every scan into its box. Absent keeps the row's location.
- Edit (`PUT .../cards/{id}`): `storageLocationId` sets it; `updateLocation: true` with no id clears it; neither keeps it.
- Bulk (`POST .../cards/bulk`): action `location` with `locationId` (absent clears), one `ExecuteUpdate` over the selected rows inside the bulk transaction. The Undo snapshot records `StorageLocationId`, so Undo after any bulk edit, edit, move or remove puts the earlier location back. If that location was deleted in the meantime, the row comes back with **no location**; Undo still succeeds (the other cards-changed check still answers 409).
- Metadata (`GET .../cards/{id}/metadata`) returns the current `storageLocationId` with or without a finish selection. The matching PUT accepts the same optional `storageLocationId` and `updateLocation` fields as Edit. Saving details and filing the card use one transaction without resending quantities. The location applies to all finishes on the resulting row. Changing a finish's language leaves any copies remaining on the source row in place. If no location change is requested, a new destination inherits the source location and an existing destination keeps its own. A foreign or unknown location returns 404 without saving details.
- Moving a card keeps its location unless the destination already has one or is a wishlist.
- **A wishlist (#119) has no locations**: its cards are wanted, not owned. Adding, editing or bulk-setting a location on a wishlist row, and importing a `location` into a wishlist, are 400 `A wishlist holds cards you want, so they have no storage location.` (clearing is allowed; the import preview marks such rows `invalid`). A row moved or copied into a wishlist arrives with no location. So no location filter, group or total ever counts a wishlist card.

**Collection page.** `CollectionPageQuery.location` is a location id or `none` (rows with no location); anything else is 400. `group: "location"` orders by location name (A to Z letters folded, as above), with rows that have no location last; the names are read fresh per request, not from the snapshot cache.

**Export and import (#122).** The full CSV ends with a `location` column (the location name, empty for none; the formula guard of every text cell applies). The plain-text export adds `| location=<name>` to a row that has one. The four app presets have no location column; the export dialog warns `Storage locations on N cards will not be included.` (singular for one card). Import reads the `location` column of the app's own full CSV, the `| location=` field of its plain-text export (the last field of a line, after notes and tags; a location name that itself contains " | location=" is read short), and the `location` field of a commit line (`CollectionImportLine.location`, at most 64 characters; a longer cell is an invalid row, and an earlier bad cell is the reason shown). Rules, in `CollectionImportService`:
- The location is matched by name among the importer's own locations (letters A to Z folded); another user's location is never used.
- **An unknown name creates the location** for the importer, in the same transaction and save as the rows, so a failed import leaves none. The preview lists the names the commit would create in `CollectionImportPreviewDto.newLocations`, in the order the file first names them, so the client can show "Creates 3 new locations".
- Preview and commit use the first nonblank location for each printing, language and board. Later finishes of that row consume no extra slots. If every location cell is blank, the row keeps its current location.
- The 200-location cap applies here too: the preview marks every row whose new name would pass it as `invalid` (`You can keep up to 200 storage locations.`), and a commit that would pass it is 409 with the same text and writes nothing.
- Two imports that create the same name at once: the one that loses the unique index rereads and uses the winner's location (no 500).

Tests: `StorageLocationServiceTests`, `StorageLocationEndpointTests`, `StorageLocationReviewTests`, `StorageLocationOwnerScopeTests`, `StorageLocationCardRowTests`, `StorageLocationBulkTests`, `StorageLocationReadTests`, and the `location` group row of `CollectionQueryLimitsTests`.

## Reading saved collections and decks offline (#152)

Since [mtg-client#96](https://github.com/Djester808/mtg-client/pull/96), a signed-in player
can reopen a previously loaded list or binder page when the server is unreachable. The app
tries the network first. Only a connection failure (HTTP status 0) can use a saved response.
A server rejection still reaches the caller. The status line below the navigation bar shows
when the copy was saved and warns that changes cannot be saved.

The app keeps up to 200 responses in IndexedDB and ignores copies older than 30 days.
Each key includes the username and
request URL. A binder query also includes a hash of its request body, so changing the page,
sort order or filters can require a new online visit. The cache stores response bodies and
timestamps without authentication headers. Signing out or starting without a session clears
saved reads.

While the offline notice is visible, the binder disables Add Cards, Scan, import, export and
the quantity controls. Creating a collection or deck, importing a deck and opening Build with AI
from the deck list also require a connection. The app does not queue writes. Exports and value
history are excluded from the cache. Starting the app without a connection is tracked in #150.

## Collection export and local value visibility

**Collection header (#366).** Since [mtg-client#99](https://github.com/Djester808/mtg-client/pull/99),
the binder name shares a line with Collections on phones. The header shows the card count,
the USD market value and the number of copies with known prices. Unknown prices are excluded.
The eye button hides the amount and priced-copy count on this device. This preference leaves
public sharing and exported files unchanged.

Insights opens a grid of charts (#427): one column on a phone, more as the width allows, with
Value over time across two columns once two fit. Nothing in it scrolls; the page scrolls past
it. Colour rows show each mana symbol once beside the colour's name (#435).
Import, Scan and Add cards retain their existing flows. Export covers the whole binder even
when filters are active. Choose Full CSV or Plain text directly, or choose More formats to
open the same export dialog used by the deck page (`app-export-dialog`). The collection
dialog lists Full CSV first, then Plain text, ManaBox, Moxfield, Archidekt, TCGplayer and
TCGplayer Mass Entry (#371). Each format has a description and a Download button. The
browser uses the file name from Content-Disposition when available and the format's
default file name otherwise.

GET /api/collections/{collectionId}/export?format=csv|text is authenticated and owner-only; deck ids and foreign ids return 404. It exports the full collection, independent of client filters. CSV splits regular, foil and etched quantities into separate rows, preserving printing/oracle IDs, name, set, language, condition, purchase price/currency, original market prices, tags, multiline notes and added time. Prices appear twice: invariant decimal units (purchasePrice, priceUsdAtAdd, ...) and whole cents (purchasePriceCents, priceUsdAtAddCents, ...). Fields are quoted; formula-leading text is neutralized for spreadsheets. Plain text is one line per card and finish: the count, the name (*F* foil, *E* etched), then its details. Each line ends with ` | scryfallId=… | unpinned=… | finish=… | language=… | board=… | condition=… | purchasePriceCents=… | currency=… | notes=… | tags=…`, so the lines do not paste into another app's list import, but this app's import reads them back (#322, "Text lists" above), with the note on one line. Empty collections export a CSV header or empty text file. Responses use no-store. A read transaction keeps row metadata consistent with quantities.

**CSV presets for other apps (#117).** `format=manabox|moxfield|archidekt|tcgplayer`
writes `collection-<preset>.csv` with one row per owned finish. The columns include name,
set code, collector number, finish, quantity, condition and language. ManaBox and
Archidekt also include the Scryfall ID. The CSV importer (#116) reads these layouts.
TCGplayer's Printing column records etched copies as Foil. Choose Full CSV to keep
the original finish, board, purchase price, tags, notes and storage location.

**TCGplayer Mass Entry (#322, #371).** Export → More formats… → TCGplayer Mass Entry
requests `format=tcgplayer-mass-entry` and downloads `collection-tcgplayer-mass-entry.txt`.
Each line contains `N Name [SET] number`, or just the quantity and name for an unspecified
printing. The export adds the quantities for identical lines across finishes, languages
and boards. Four nonfoil and two foil copies of Lightning Bolt from M11 give one line,
`6 Lightning Bolt [M11] 149`. The text importer treats all six as nonfoil. Reimporting
that line into the same English main-board row sets its nonfoil count to six and leaves
the two foil copies in place, for a total of eight. The proposed Copy counts section
shows six copies now and eight after import. Repeating that import leaves eight copies.

Language spellings are sourced for 11 of Scryfall's 20 languages only (en, es, fr, de, it, pt, ja, ko, ru, zhs, zht, from MtgCsvHelper's per-site maps). The other nine — `he`, `la`, `grc`, `ar`, `sa`, `ph`, `qya`, `dw`, `tlh` — have **no documented spelling in any of the four apps**. They are written in the spelling this app's import reads (Scryfall's language name for Moxfield and TCGplayer, the code in capitals for Archidekt, the code as it is for ManaBox), so they round-trip here, but the other app may reject them. They are never written as English. The import accepts all 20 codes and Scryfall's names for them (`Quenya`, `Dwarvish`, `Klingon` included). The TCGplayer preset puts the card name in `Name`; TCGplayer's own export also has `Simple Name`, and which one its import needs is unverified. Tests: `CollectionExportPresetTests` (round trip through the import per preset, the exact header and the 11 sourced language spellings, asserted per app, with no assertion on the nine undocumented ones; those are checked only through our own import and the word layouts, the etched-to-Foil case).

**What each preset loses (#329).** `GET /api/collections/{collectionId}/export/limits`
returns `{ presets: [{ format, warnings, fixed }] }` for the four CSV presets followed by
`tcgplayer-mass-entry`. This owner-only request returns 404 for decks and foreign IDs.
It uses `no-store` and the `collection-query` rate limit. The owner check and the single
`AsNoTracking` row query run in one transaction without looking up card definitions.

The dialog displays the server's sentences beside the matching Download button and
links them to it for screen readers. The check runs each time the dialog opens.
Downloads stay available while the request is pending. On failure, the dialog announces
that it could not check for losses and suggests Full CSV.

- `warnings` count affected copies across every board and finish. All five presets warn
  about unspecified printings, notes, tags, purchase prices and storage locations when
  present. The CSV presets also warn about unsupported languages and lost board details.
  TCGplayer CSV warns when etched copies become foil. Mass Entry warns when foil or
  etched copies lose their finish, and says that imported back here they count as nonfoil
  when the printing has it (otherwise foil, then etched). The warning names only the
  finishes held, each with its count, e.g. `2 foil cards…`, `1 etched card…` or
  `2 foil and 1 etched cards…` (#412).
- `fixed` lists limits that apply even when there are no warnings. All five omit added
  dates and prices at add. Moxfield and both TCGplayer formats omit the Scryfall ID.
  TCGplayer CSV uses the Name column, whose acceptance by that app is unverified.
  Mass Entry also leaves out language, condition and board.

See `CollectionExportPresets.Limits` and `MassEntryLimits` for the wording,
`CollectionExportLimitsTests` for the counts and `CollectionExportLimitsEndpointTests`
for all five formats, response headers and owner checks.


## Compleat parity extension (2026-10-21)

Ownership now distinguishes nonfoil, foil and etched quantities on the printing/language row. QuantityEtched defaults to zero; omitting it in an update preserves the existing etched count. A quantity-only update preserves notes; use UpdateNotes=true to explicitly clear shared notes. A row is empty only when all three quantities are zero.

Each owned finish has independent condition, tags, private purchase price/currency, acquisition timestamp and price-at-add snapshot. FinishMetadataJson stores these details without splitting existing rows. Legacy rows fall back to their original metadata. The owner's `CollectionCardDto.FinishData` contains condition, tags, acquisition date and market snapshot; purchase details are returned only by the owner-only metadata endpoint.

**One note per card (#121).** A card row has one note, `CollectionCard.Notes`, edited through `PUT …/cards/{rowId}` (`notes`, `updateNotes`) and returned as `CollectionCardDto.Notes`; finishes no longer carry their own. Migration `MergeFinishNotes` appended every per-finish note to the row note as a `Nonfoil: …` / `Foil: …` / `Etched: …` line, then removed `Notes` from every finish entry. A finish note is skipped only when its trimmed text equals the whole original row note or the whole note of an earlier finish; finishes that share one note share one line (`Nonfoil, Foil: x`). Whole notes are compared, never substrings. Nothing is truncated, so a merged note can be longer than the 4,000-character limit: it is stored and returned in full, a quantity-only update keeps it, and saving it again through `PUT …/cards` returns 400 until it is shortened. Rolling back (`Down`) keeps the row note in the database, but the previous code reads it only for a finish with no stored entry, so after a rollback a finish with stored details shows no note in the old metadata panel and the full export. When an older client sends `notes` to `PUT …/metadata`, the server ignores the field without error and leaves the card note unchanged (#376). The full CSV and text export write the row note on each finish line. A finish moved to another language takes the note along: a new row starts with it, an existing row has its new lines appended (see "Card notes" under the transfer semantics). None of it reaches anonymous readers (see "Public deck rows (anonymous readers)" above).

**A fixed language list (#121).** A card's `Language` is one of Scryfall's 20 codes (`en ja de fr it es pt ko ru zhs zht he la grc ar sa ph qya dw tlh`). The list and its aliases (`jp`, `Japanese`, `zh_CN`, `kr` …, case and outer spaces ignored) live once, in `CollectionImportFormat`; `CollectionMetadataService.NormalizeLanguage` maps through it for add (`POST …/cards`), metadata edit (`PUT …/metadata`) and import commit, and anything else is a 400 ("Choose one of the listed card languages."). `GET /api/collections/languages` (signed in) returns `[{ code, name }]` in that order for the client's picker; the names are the export's (`CollectionExportPresets.Word`), so `zhs` is "Chinese" and `zht` "Traditional Chinese". Migration `CanonicalCardLanguages` maps every stored value through a snapshot of the alias table; a value it does not know becomes `en` with `Language before cleanup: <old>` appended to the row note (an empty or blank value becomes `en` with no line). Rows that then share a unique key (collection, printing or unpinned card, board, language) are merged before the language is written: the survivor is the row already on the code, else the earliest added, else the lowest id; quantities are summed, notes joined (blank or already-present lines skipped), tags unioned case-insensitively and sorted, and finish metadata is `json_patch`ed with the survivor winning field by field, except that a finish both rows carry gets the union of both rows' tags for it (trimmed, blanks dropped, case-insensitive, sorted). Every condition or purchase price the survivor replaced is appended to the note, one line each, after the joined notes: `Foil condition before merge: LP`, `Foil purchase price before merge: 2.50 USD`. Unreadable finish JSON is left out of the patch. **Merged tags can exceed 20.** The migration does not cap row or finish tags, so it never drops one. Such a row keeps all of them. Until it is cut to 20 or fewer, a metadata save that sends the whole list is a 400 (`[MaxLength(20)]`), and so is a bulk `tag` on it. A bulk `untag` and a bulk condition change add no tag, so they work at any length (see "Lists past 20", [#1057](https://github.com/Djester808/MtgEngine/issues/1057)). The client (#121 PR 3) shows the count as `n/20` and allows removal while the count is over 20. `Down` keeps the codes. The add and metadata `language` fields take up to 19 characters (`CardRowLimits.Language`, the longest alias, `Portuguese (Brazil)`), so every alias reaches the mapping. Tests: `CollectionLanguageTests` (every code and the aliases, rejects, the snapshot agrees with the live table, the migration's mapping, unknown → en + note, an empty value with no note, both collision merges, per-finish tag union and the condition and purchase-price note lines, and the language cap equal to the longest alias), `CollectionLanguageEndpointTests` (the list, add (including `Portuguese (Brazil)`) and metadata through the pipeline) and the import commit case in `CollectionImportServiceTests`.

Passing finish=nonfoil|foil|etched selects that finish. A language change with a selected finish moves only that finish; an existing owned finish in the destination language is a conflict.

Migration AddIndependentCollectionFinishes adds fields with zero/empty defaults and nullable price snapshots; it does not replace existing collection rows. History records etched delta and remaining count. Collection totals, deck totals and legality include all finishes, while each finish is valued at its own actual market price.

Collection mutations return X-Compleat-Undo, X-Compleat-Undo-Expires, X-Compleat-Undo-Collections and X-Compleat-Undo-Kind. Undo atomically restores both transfer ends, verifies owner, expiry and single use, and rejects a newer-state hash mismatch. Edit/move offers last five seconds; last-add offers last one hour. Deck additions use the same mechanism for Explore visit Undo. No operation silently overwrites newer card changes.

CSV and text export include every owned finish and owner metadata. An unspecified printing exports empty set/collector fields. CSV formula-leading values are escaped. Global printing ownership excludes decks and other owners. The collection UI pages 100 matching rows and releases offscreen tile/text content; global filtering and Insights still use the complete collection in memory.

## Binder controls (#365)

Use **Search this collection by name** to narrow the binder. The menu suggests up to
eight distinct names from the loaded page. Its thumbnail, mana symbols and set symbol
come from the same printing. A missing image leaves the name usable. Enter chooses
the first suggestion for the typed name. The arrow keys change the selection and
Escape closes the list. The binder query still searches the whole collection.

On desktop the field contains **Match case**, **Whole word** and **Regular expression**.
On phones these switches are in **Filters** to leave room for the search prompt.
A query error appears beside the field. Filters apply immediately. The badge counts
active filters, including search and its options. Remove one with its chip or use
**Clear all**. The Set picker uses the binder's set codes across pages and shows
Scryfall set symbols and catalog names when available. **Duplicates only** means
“Printings you own more than one copy of.”

**View** summarizes the current layout and sort or grouping. Choose List, Grid or
Build, then choose the card display for that layout. Grouping disables the sort
controls and keeps the last sort for when you return to **No grouping**.
Zoom runs from 50% to 200% in 25-point steps. **Reset** restores an ungrouped
Grid with Half cards, ascending name order, 100% zoom and separate printings.
Reset leaves search and filters intact. **Select** sits outside View. Entering Build
ends selection. On phones the View sheet has Reset in the header and Done at the bottom.

## Card catalogue search order (#954)

`GET /api/cards/search` returns `CardDto[]`. Each card's `scryfallId` is the public printing
id for its set, collector number, pictures, prices and finishes (#1180). Use it when adding
the shown printing. A set or rarity filter can select a different printing from the first
one in `GET /api/cards/{oracleId}/printings`. Both `cardId` and `oracleId` remain the Oracle id.

This field has the same meaning on every `CardDto` and is null for a definition without
a source printing. A deck or collection row's own `scryfallId` is still its saved choice.
An unpinned row keeps that field null while `cardDetails.scryfallId` names the printing
shown. If a saved printing cannot be resolved, the details identify the fallback printing.
A card in a suggestion or land advice stored before this field existed also has null: the
stored answer is served as it is, and a missing id never asks the model again.

`GET /api/cards/search` defaults to `sortBy=name`. A bare name, a quoted phrase or
the name part of `(name:"Forest" or o:"Forest")` sets the order, including alongside
filters such as `t:land`. The search ranks matches before applying `offset` and `limit`.
Plain name matching ignores accents unless Match case is on. A bare word beside `o:`
requires both to match. `name:"x"` beside `o:"x"` keeps either. An empty or unreadable
text filter cannot match on its own.

`GET /api/cards/sets` accepts the same `matchCase`, `matchWord` and `useRegex` switches as
card search, all false by default. They apply to cards, including exclusions and the counts
under a rarity filter. Match case also applies to rules text. Whole words and patterns apply
only to card names and skip subtype expansion. A set can still match its own name or code
as literal text ignoring case, even in pattern mode.

Search and sets accept up to 1,024 characters in `q`. Add Cards sends the text twice,
in `name:` and `o:`, before appending filters. Quotes inside that pair, or inside the cover
picker's single `name:"..."`, are part of the text, even while typing `Dr. Leonard "Bo`. Explore keeps its 200-character limit.
`GET /api/cards/by-name` accepts up to 1,024 characters in `name`. Longer inputs
return 400. After exact and live fuzzy lookups miss, the fallback ranks literal
name matches. It ignores query syntax and does not expand creature subtypes.

Brackets can group the name or the filters. `(goblin) t:creature`,
`(goblin t:creature)` and `goblin AND t:creature` all narrow
the creature search to goblins. For compatibility, `goblin or t:creature` keeps all
creatures. A bare name joined to a filter by `or` adds no name requirement or
extra results outside the filter. Names such as `Fact or Fiction`, `Rise and Shine`
and `Erase (Not the Urza's Legacy One)` keep their words and parentheses.
An `and` beside a filter is a joiner on either side, so `t:creature and goblin` finds goblins. Quotes around a single phrase
are optional. Quotes within a name such as `Henzie "Toolbox" Torre` stay in place.

Phone keyboards can supply `“ ” „ ‟ « »` in place of straight double quotes.
Card search (including Add Cards in a collection or deck), Explore card search
and the set list read `t:“Time Lord”` as `t:"Time Lord"`. Names and rules text
can themselves contain these marks. In `o:` and `t:` values `’` and `‘` match
`'`, so `t:urza’s` finds what `t:urza's` finds. Elsewhere they stay as typed.
Regex patterns keep the exact characters between the delimiters.

With or without a minus, stray signs around a single type word are ignored.
`t:(goblin)`, `t::goblin`, `t:goblin!` and `t:'goblin'` mean `t:goblin`.
Write `(t:goblin or t:elf)` to group alternatives. A lone closing double quote
straight after a letter or digit of a bare rules word is ignored too, so
`-o:draw"` excludes cards containing `draw`, while `o:card."` still finds the
end of a quoted ability. Other signs are searchable rules text. Use quotes to keep spaces and
brackets together, as in `o:"(tap): +1/+1"` or `-o:"Can't!"`.

Filter values can be quoted. The supported mana value comparisons are `cmc=`,
`cmc<=` and `cmc>=`. Positive words with unsupported operators such as `cmc>3`
and `mv<=3` are ignored, even alongside other filters. On its own `cmc>3` leaves
the search unrestricted. Unknown fields such as `foo:bar` and `x>y` remain name
text, as do bare brackets such as `(((`.

Put a minus directly before a filter to exclude its matches. Card search, Explore
card search and the set list share this rule. Each exclusion outside the type
expression narrows the whole search, just like `-f:modern`.

| Query | Cards left out |
|---|---|
| `-c:r` | Cards whose colour identity matches red under the selected colour mode |
| `-r:rare` | Rares |
| `-cmc>=3` | Cards with mana value three or more |
| `-s:abc` | Cards with any printing in ABC, even if printed elsewhere |
| `-o:"draw a card"` | Cards with that phrase in their rules text |
| `-name:"Forest"` | Matches for the same positive name search |

Only type expressions support a minus before brackets. Unsupported exclusions
such as `-pow>3`, `-mv<=3`, `-id:r` or `-(t:elf c:g)` return 400 with
`A minus is not supported here.` Use `c:` for colour identity.
Hyphens in `Jace-like`, `"-t:land"` and `-Jace` stay literal. Card search
returns no cards for `-` alone. With a space, `- t:land` finds lands with
a hyphen in their name.

`t:elf or -c:r` finds Elves that are not red: an exclusion of anything but a
type word narrows the whole search. A query takes at most 32 such exclusions;
one more is a 400. Type words with a minus count towards the type word limit
instead.

A filter needs a space or an opening bracket before it. `c:r,t:goblin`,
`c:r-t:goblin` or `(t:elf)r:rare` is a 400 with
`Put a space before each filter.`, so no filter is dropped without a word.
A word with an apostrophe between letters stays in the name when it ends at the
colon, as in `Urza's: x` or `don’t: x`. With a value after the colon it is a glued
filter and a 400: `c:r't:goblin` or `Urza's:lea`.
A type word or exclusion can follow a closing bracket without a space.
`[t:goblin]t:elf` requires both subtypes.

### Type words

Use `t:` once per value. Adjacent words must all match, including card types.
`t:artifact t:creature` finds artifact creatures. For either type use
`t:artifact or t:creature`. The same rule applies to supertypes and subtypes.

| Query | Matches |
|---|---|
| `(t:goblin or t:elf) c:r` | Goblins or Elves that pass the red colour filter |
| `t:goblin t:elf` | Cards with both subtypes |
| `(t:instant or t:aura)` | Instants or Auras |
| `(t:legendary or t:snow) t:land` | Legendary lands or snow lands |
| `t:kindred` or `t:tribal` | Both spellings of the card type. A Kindred Instant — Goblin also matches `t:instant` and `t:goblin` |

Within type expressions, adjacent terms bind before `or`. Round and square brackets
can nest, and a bracket ends a word wherever it stands outside quotes, so
`r:mythic(t:goblin)` keeps both filters. Other filters such as colour, rarity and name
keep their own rules above and apply to the whole type expression, wherever they stand:
`t:goblin c:r or t:elf` is `t:goblin or t:elf c:r`, and in
`t:goblin or r:rare or t:elf` the two type words are alternatives and the rarity
applies to both.

The minus applies to the next type word or the entire bracketed type expression.
It reverses the result after checking the same faces as the positive search.

| Query | Matches |
|---|---|
| `-t:land` | Nonlands |
| `-t:legendary` | Nonlegendary cards |
| `t:creature -t:goblin` | Creatures without the Goblin subtype |
| `t:elf or -t:creature` | Elves and all noncreatures |
| `-(t:goblin or t:elf)` | Neither Goblins nor Elves |
| `-(t:goblin t:legendary)` | Everything except legendary Goblins |
| `-(-t:goblin)` | Goblins |

A set matching by name still needs a matching printing when the query includes
a subtype, format, rarity or exclusion. With positive card types and supertypes alone
it is listed anyway. Type searches allow 32 levels of brackets and
256 type words within the existing query length limit; a query past either is a 400
that says which limit it passed.

Card types, supertypes and subtypes use all parts of a split, adventure (omen cards
included), flip or prepare card. Different words can match different parts, so
`t:dragon t:omen` can find a Dragon with an Omen. Cards that turn over use the front
alone. Returned card characteristics
and deck counts still use the primary face. A Kindred Instant still reports `Instant`.

Values ignore case. Use a whole subtype, quoting a multiword one as in `t:"Time Lord"`.
A comma, semicolon or full stop after a word is dropped. An unclosed quote or an
unknown word such as `t:goblni` cannot match, but another branch of an `or` can.
Inside an exclusion, a type value with a stray quote could reverse a miss into a
match for every card. `-t:"goblin`, `-t:goblin"` and `-(t:"goblin)` return 400 with
`A minus is not supported here.`, as do `-(t:”goblin)` and `-t:`. So does an
excluded type with no letter or digit, such as `-t:!`, `-t:'`, an unclosed
`-t:(goblin` or `-t:(goblin or t:elf)`. This also applies
inside nested groups and square brackets. A well-formed unknown type or set
matches nothing, so `-t:goblni` and `-s:zzzz` exclude nothing. `type:` stays name text.

### Name ranking

1. The whole name equals the text, ignoring case and accents.
2. One face of a split name equals the text.
3. The name starts with the text.
4. The text appears between word boundaries in the name.
5. The text appears elsewhere in the name.
6. Only rules text or a subtype matched.

Within each group, names beginning with a space or punctuation follow letters and
digits. `sortDir=desc` reverses the names within those sections. Group priority and
the final ascending Oracle ID tie-breaker stay fixed. Regex and filter-only queries
use the same name order without groups. `sortBy=cmc` still orders by mana value.
Explore card searches share the catalogue search. Binder queries have their own ordering.

### Format legality in catalogue searches

`f:commander` and `format:commander` keep cards marked `legal` or `restricted`.
`-f:commander` and `-format:commander` keep the rest, including cards with no
Commander legality data. Unknown formats and rarities are ignored in positive
filters. Excluding an unknown format or rarity returns 400.
Search accepts `commander`, `brawl`, `standard`, `modern`, `pioneer`, `legacy`,
`vintage` and `pauper` in any case. Brawl uses the deck rules' `standardbrawl` pool.

Like repeated rarities, positive formats are alternatives.
`(f:standard or f:modern)` and `f:standard f:modern` both accept cards in
either pool. Every exclusion applies, regardless of order or joiner.
`f:standard -f:modern` keeps Standard cards outside Modern.
`f:"commander"` means the same as `f:commander`.

Combine these filters with card text and color identity in `q`. For example,
`c:bgc f:commander` finds Commander cards within black and green, including
colorless cards, before sorting and paging. The filter also applies to
`GET /api/cards/sets` (even for a set name match) and `GET /api/explore/search`
with `kind=card`.

## Color identity filters (#749)

The binder, deck grid and Add Cards start on **Includes**. Green finds The Chief Warg
(black-green), as do Black and Black + Green. Red does not. The mode compares the
card's color identity with the picked W/U/B/R/G colors.

| `colorMode` | Black + Green matches |
|---|---|
| `includes` | Both colors, with any additional colors |
| `only` | Mono-black, mono-green or black-green |
| `exactly` | Black-green and no other colors |

C adds colorless cards independently. M restricts colored results to two or more
colors. M alone finds all multicolor cards. With no pips there is no color filter.
The Filters panel's header says "5 cards", or "3 of 5 cards" while a filter is active, from
`pageData.matchingCopies` and `valuation.copies`, the same copies the collection header counts,
foils and etched included.

Send `colorMode` beside `colors` in the collection query body or alongside the existing
`q=c:bg` on GET /api/cards/search and GET /api/cards/sets. An omitted mode preserves
`only` for older requests, Home, commanders and the forum. Unknown modes return 400.
Offline pages are cached by request, so a new combination may need an online visit.

## Binder filter choices (#365, #897, #935)

The collection command bar can request `POST /api/collections/{id}/filter-choices` with
`{}` or a `tagPrefix` up to 64 characters long. The response includes the card type
names present across all pages in `types` and up to eight matching values in `tags`.
Tags are distinct and sorted without regard to case. An exact match comes first. Only
finishes with copies contribute tags, using the same finish metadata and row fallback
as the exact tag filter in the page query. The prefix lookup leaves that filter unchanged.

All other choices cover the whole collection, whatever the prefix or current page.
Only rows with copies contribute. Choice arrays use the field names of `CollectionPageQuery`
except that one suggestion from `tags` is sent as `tag`. For a single-choice filter send
one value from the array.

| Response field | Values to send to `POST /api/collections/{id}/query` |
|---|---|
| `colors` | Present identity letters in W, U, B, R, G order, then `C` for colourless and `M` for multicolour when present. Use `colorMode: "includes"` to find a colour within a larger identity. |
| `cmc` | Strings `0` through `6` and `7+` for seven or higher. Older `6+` and exact numeric queries still work. |
| `rarities` | Rarity strings from the same card details as the page. |
| `finish`, `condition`, `language` | Owned finishes in nonfoil, foil, etched order, recorded condition codes on those finishes and row language codes. |
| `set` | Objects with `code` and `name`. Send the lower-case code. Newest release first, undated sets last, ties by name then code. A missing name uses the upper-case code. |
| `location`, `hasNoLocation` | Used locations as `id` and `name`, ordered by name. Send the id or, when the flag is true, `"none"`. Names come from the owner's current list so a rename appears on the next request. |
| `duplicatesOnly` | True when a single row holds at least two copies across its finishes. Separate printings or languages do not combine. |

The additive `uniform` array names the choice fields whose single offered value is
known for every owned copy. For example, `"uniform": ["types", "condition"]` means
selecting the only type or the only condition preserves both `pageData.total` and
`pageData.matchingCopies`. The possible names are `types`, `colors`, `cmc`, `rarities`,
`finish`, `condition`, `language`, `set`, `location` and `tags`. Active page filters do
not narrow this whole-binder check. Clients can ignore the field.

- Two types or two colors on one card rule out that field. Mana values share the
  same buckets as the choices, so 7 and 8 both count as `7+`.
- A mixed-finish row rules out `finish`. Every owned finish must carry the same
  condition for `condition` to qualify, and likewise for `tags`. A prefix must
  still offer the binder's sole tag. Hiding a second tag cannot make it uniform.
- `location` requires one owner-visible location on every row. Unfiled rows still
  set `hasNoLocation`. Neither that flag nor `duplicatesOnly` is a choice array.
- Missing catalog details rule out `types`, `colors`, `cmc`, `rarities` and `set`.

An unresolved card still contributes its saved details and matches `C`, as on the page.
It contributes no type, mana value, rarity or set. Empty collections return empty arrays
and false flags. Clients reading only `types` and `tags` can keep doing so.

The owner check precedes each lookup. Missing collections, decks and binders belonging to
another user return 404. Responses carry `Cache-Control: no-store`. The server builds an
index on first use of the current collection snapshot and searches the sorted tags by
prefix. A new snapshot after a card edit or a catalog update gets its own index. No typed
prefix becomes a cache key, and ordinary page and card update responses stay the same size.

## Server collection reads and complete regex (2026-10-21 follow-up)

The collection screen now uses owner-only POST /api/collections/{id}/query, returning a CollectionDetailDto whose Cards contain only the requested page. PageData contains the actual page, page size, matching total, full row count, full valuation, ten compact Insights summaries, set options and a query notice. Default pages contain 100 rows; supported page sizes are 20–200. Filters and sorting run across the collection before pagination, including finish-specific condition/tag matching and language. Page indices clamp after removals. Section ordering is global. Same-card mode pages whole oracle groups so a printing group cannot be split; its page may consequently contain multiple stored printing/language rows per tile. Filtering/group changes reset to page one; mutations and Undo retain the current query and refresh authoritative totals. The browser no longer downloads the full collection to compute filters or Insights.

Query and export share the per-user `collection-query` rate limit (a burst of 60, refilling 30 every ten seconds, sized for search-as-you-type) and `POST /api/decks/import` has its own `import` limit (5 a minute); past either, a 429 with `Retry-After` (README "Rate limits").

POST /api/collections/{id}/rows accepts at most 100 oracle IDs and resolves only those owner rows for card sheets and the currently browsed Add Cards results, including printings/languages outside the active page. Both read endpoints reject foreign collections and deck IDs. Metadata/merge HTTP responses avoid full card arrays; their views refetch the current page. The legacy full-detail service remains available internally to exports and other existing consumers. Broad metadata queries still scan and resolve collection rows on the server; this change bounds browser loading rather than claiming an indexed database plan for every metadata expression.

### Regex mode (#1131)

The collection page's `query` field searches literal owned names and Oracle IDs.
In plain text, phone double quotes match straight quotes in a name and vice versa.
The field does not interpret catalogue filters. In regex mode all quotes in the
pattern keep their original spelling.

Three routes run patterns through `RegexSearch`. `GET /api/cards/search` and
`GET /api/cards/sets` take `useRegex=true` for card names and excluded name terms.
Rules text stays literal. `POST /api/collections/{id}/query` takes `regex: true` for owned
card names (query capped at 200 characters, #29). Regex takes precedence over whole-word matching.
An invalid name pattern refuses the whole card search or set list, even when excluded or paired
with a matching rules text clause. Both `name:"(abc"` and `-name:"(abc"` return
HTTP 400 with ProblemDetails detail “This pattern is not valid. Check its brackets and symbols.”
The collection query returns HTTP 200, no rows and `pageData.queryError`
“This regular expression is invalid.”

Each search has two seconds of matching across all its patterns. Only time inside the engine
counts, at most 50 ms (the match timeout) for one try. A name that reaches the timeout is tried
once more: a second timeout means the pattern is slow, an answer means the computer paused and the
scan goes on. No name is ever skipped. A slow name or a spent budget refuses the whole search:

- Card search and the set list return HTTP 400 with ProblemDetails detail “This pattern is too slow. Try a simpler one.”
- collection query: HTTP 200, no rows, and `pageData.queryError` “This expression took too long to
  run. Refine your expression.”

A cancelled request stops the scan and is not reported as a slow pattern.

Matching keeps the culture-invariant .NET engine. `RegexOptions.NonBacktracking` cannot run
lookarounds or backreferences. It also changes repeated-group capture history, though these searches
only ask for a Boolean match. Switching even supported patterns would change timeout behaviour,
including which nested repetitions finish successfully.

### Insights payload (#753)

`POST /api/collections/{id}/query` (in `pageData`) and every card change (in `summary`) carry the
same ten sections: Mana curve, Colors, Types, Rarity, Sets, Finish, Color identity, Most valuable,
Movers since added, Acquisitions. Titles, order and `{ title, money, points, max }` are the contract
older clients and saved offline copies use. The fields below were added beside them; a section that
has none leaves the field out of the JSON.

| Field | On | Meaning |
|---|---|---|
| `tailLabels` | any cut section, and any `valueSeries` | The last point, labelled `Other`, is the sum of this many labels. Absent: nothing was cut, and an `Other` point is the card type. A section lists ten labels before it cuts |
| `lands` | Mana curve | Land copies counted at mana value 0 |
| `buckets` | Color identity | `W U B R G Colorless Multicolor`, always all seven in that order, zeros included. `points` keeps the exact combinations |
| `valueSeries` | Mana curve, Types, Rarity, Sets, Finish, Color identity | `{ points, tailLabels?, priced, unpriced }` in dollars, unrounded, with its own order, cut and tail. Color identity uses the seven buckets. A label worth nothing is left out, except a bucket. `priced` and `unpriced` count each copy once |
| `gains`, `losses` | Movers since added | The five largest changes each way, largest first; losses are negative. `points` stays the ten largest changes in either direction |
| `oracleId`, `scryfallId`, `artUri`, `copies` | each point of Most valuable and Movers | See below |

- **Every value series except Types adds up to `valuation.value`.** A card with two types is in both.
- **One card, one point.** Most valuable and Movers are keyed by oracle id. The ids, name and art come
  from the printing whose copies are worth the most, in both sections; on a tie a row that names its
  printing wins, then the lowest Scryfall id. `scryfallId` is absent when that row names none.
  `copies` is how many copies the amount covers over all printings: the priced ones in Most valuable,
  the ones that also have a price at add in Movers. A card whose changes cancel out is not a mover.
- **Stable.** Ties end in the label or the oracle id, so the row order never changes the answer.
- **The charts and the filters agree.** For any clickable mark, the filter for that mark alone gives a
  `matchingCopies` equal to the mark. A card with no details is `Colorless` in the buckets, as the `C`
  filter finds it, and `Unknown` elsewhere; no mana value filter matches it (`0` used to).
- **`pageData.matchingCopies`** counts the copies behind `total`, over every page: only copies of a
  finish that passes the finish, condition and tag filters together. 3 nonfoil and 1 foil under
  `finish: "foil"` count 1. It is 0 with a `queryError`.
- **Built once per snapshot.** `CollectionReadService.Summarize` keeps the summary beside the cached
  snapshot (one owner, collection, revision and catalog) in a weak table, so page turns reuse it,
  concurrent first readers share one build, a card change builds a new one, and it goes when the
  snapshot goes.
- **Owner-only.** `PublicDtoPrivacyTests` lists `CollectionInsightDto`, `CollectionValueSeries` and
  `CollectionInsightPoint` as private, so no anonymous response can carry them.

**Saved views.** `GET` and `PUT /api/preferences` return an optional `insightViews` map stored in
the preferences JSON. The map holds up to 13 sections. Each choice applies to the whole account,
not to one deck or collection. Deck and collection Insights share `manaCurve`, `types` and
`mostValuable`. `colorBalance`, `priceByGroup`, `subtypes` and `deckRarity` belong to the deck's
Insights. The other six belong to the collection's. PUT replaces the forum and
collection preferences and the deck layout. It updates only the Insights sections supplied.
Omitting `insightViews`, sending `null` or sending `{}` keeps all saved views.
Concurrent saves to different sections preserve both choices.
PUT returns the merged map. To restore a section's default, send its first view below.
`InsightViewsAttribute` checks the exact names. An unknown section or a view that the section
doesn't offer returns 400 and nothing is saved.

| Section | Views, default first |
|---|---|
| `colors` | `donut`, `bars`, `table` |
| `manaCurve` | `columns`, `table`, `line` |
| `types` | `bars`, `table`, `icons` |
| `sets` | `tiles`, `bars`, `table` |
| `rarityAndFinish` | `splitBar`, `bars`, `table`, `donut` |
| `mostValuable` | `art`, `bars`, `table` |
| `movers` | `gainsAndLosses`, `table`, `art` |
| `cardsAdded` | `columns`, `table`, `runningTotal` |
| `valueOverTime` | `line`, `changes`, `table` |
| `colorBalance` | `donut`, `splitBar`, `table` |
| `priceByGroup` | `tiles`, `bars`, `table` |
| `subtypes` | `bars`, `table` |
| `deckRarity` | `splitBar`, `bars`, `donut`, `table` |

Tests: `CollectionInsightsTests`, `PreferencesTests`.

### Saved deck view (#845)

`GET` and `PUT /api/preferences` return the account's deck view. It is separate from the
collection view. All fields are optional. PUT checks exact spelling and case.

| Field | Accepted values |
|---|---|
| `deckLayout` | `list`, `grid`, `stacks`, `free`, `visual` |
| `deckGroup` | `none`, `cmc`, `type`, `creature-split`, `name`, `subtype`, `color`, `color-identity`, `rarity`, `artist`, `set`, `price`, `month` |
| `deckSort` | `cmc`, `name`, `price`, `rarity`, `added` |
| `deckSortDir` | `asc`, `desc` |
| `deckDisplay` | `full`, `half`, `name`, `text`, `thumbnail` |
| `deckZoom` | 0.5 to 2.0 inclusive |
| `deckSwapMode` (Build) | `true`, `false` |

Omitting `deckLayout` or sending `null` clears it. For the other six fields, either keeps
the saved value. Sending `false` turns Build off. An invalid value returns 400 and saves nothing.

GET returns old layouts unchanged. The server keeps `visual` because only the client knows
the old direction. The client uses Stacks for columns and Grid otherwise (#847).

### Query bounds (issue #29)

`CollectionPageQuery` is validated before the service runs; a violation is a 400 ValidationProblemDetails naming the field:

| Field | Bound |
|---|---|
| `query` | at most 200 characters |
| `finish`, `condition` | at most 8 characters |
| `language`, `set` | at most 32 characters |
| `tag` | at most 64 characters |
| `cmc` | at most 4 characters: one exact value (`0`, `6`, `14`), `6+` or `7+` |
| `colorMode` | optional, `includes`, `only` or `exactly` |
| `colors`, `types`, `rarities` | at most 20 entries, each 1–32 characters |
| `sort` | `name`, `cmc`, `quantity`, `set`, `rarity`, `price`, `added` |
| `sortDir` | `asc`, `desc` |
| `group` | `none`, `name`, `cmc`, `type`, `creature-split`, `color`, `color-identity`, `rarity`, `artist`, `set`, `subtype`, `month`, `price` |
| `page` | 1 or more (clamped to the last page) |
| `pageSize` | 20–200 |

The allow-lists are exactly the values `CollectionReadService.Order` and `CollectionReadOrdering.Group` handle, and exactly what mtg-client offers (`SortBy`, `CardGroupMode`).

Verification: CollectionQueryLimitsTests drives every bound through the real pipeline. Rate limiting of query and export is the `collection-query` policy from issue #65. CollectionReadTests covers bounded pages, global summaries/filtering/order, whole oracle groups, full regex constructs and length, invalid expressions, timeouts, cancellation, row lookup and owner/deck guards. verify:collection-scale checks a real 201-row collection on phone/tablet/desktop and records fetch payloads, three pages, cross-page filtering, complete regex, invalid recovery and no document overflow. verify:parity-port rechecks finish metadata, language quantities, transfer/export and Undo on the same three device sizes.

### Request bounds and body size (issue #67)

Every request model bound from a body or a query string bounds every string and every list it
carries; `RequestBoundsTests` walks the routed endpoints and fails on any member without a cap.
A violation is a 400 ValidationProblemDetails naming the field, before any service runs. The
caps this issue added, beside the ones above and the AI caps of #74:

| Request | Field | Bound |
|---|---|---|
| Add card (collection and deck) | `notes` | at most 4000 characters (`CardRowLimits.Notes`) |
| Add card | `board` | `main`, `side`, `maybe`; anything else used to be filed under main |
| Add and update card | quantities | `quantity + quantityFoil + quantityEtched` at least 1 (`IValidatableObject`). An update that leaves out `quantityEtched` keeps the row's etched count, so the service makes that check against the counts the update leaves: a notes save on an etched-only row is a 200, and zeroing a row's last copy is still a 400 (#234) |
| Update card | `notes` | at most 4000 characters |
| Create/update collection, create deck | `name` | required and not blank |
| Create/update collection or deck | `coverUri` | null, or an HTTPS URL on `Scryfall:ImageHost` (default `cards.scryfall.io`) without user info or an explicit port, with no quote, bracket, backslash or whitespace (`[HttpUrl]`), because it is rendered into `background-image: url(...)`. An update may send the stored cover back unchanged, whatever its host (saved before this rule; the client sends it with every rename). A changed cover must pass. An empty or invalid `Scryfall:ImageHost` stops the start. |
| Update deck | `tags` | each at most 200 characters (the service keeps the first 60; the client's tag box has no cap) |
| Card metadata | `tags` | each at most 64 characters |
| `POST /api/collections/{id}/rows` | body | at most 100 card ids, each a Guid |
| Identify card | `imageBase64` | required; the frame itself is checked by `CardScanImage` (see "Card scanner cost" below) |
| Apply build plan | each card | `board` main/side/maybe; local oracle id and optional matching printing id (Guids up to 64 characters), mana cost and type line 200, art URI 2048 characters. See "AI build plan and the catalogue" above |
| Mana fine-tune | `activeColors` | each one character |

The controllers' own checks for blank names, blank comments, missing oracle ids, quantities and
the vision image are gone; the annotations above replace them.

**Body size.** `Kestrel:Limits:MaxRequestBodySize` (appsettings, 2,097,152 bytes; override with
`Kestrel__Limits__MaxRequestBodySize`) caps every request body. `[RequestSizeLimit]` sets
its own limit on three actions, all lower: the avatar upload (576 KB), CSP reports (16 KB, #31) and
`POST /api/vision/identify-card` (`IdentifyCardRequest.MaxBodyBytes`, 1,414,488 bytes: one 1 MB frame in
base64 plus 16 KB). Past a limit the answer is a 413
ProblemDetails with the fixed detail "The request body is too large." (`AiExceptionHandler`).
Tests: `RequestBoundsTests`, `RequestBoundsEndpointTests`, `RequestBodyLimitTests` (real
Kestrel), `HttpUrlAttributeTests`, `EachStringLengthTests`.

### Card scanner cost (#125)

Only a matching whole card name or face is verified (#1121). Any other reading answers
`verified: false` with `cardName` as the model read it, the collector number, and no ids or set.
The client can still search that text by name, where a fuzzy match is allowed; it has to show
the result as a guess beside the read text, and nothing is added without the player's tap.

For a verified card, the scanner checks a collector number within the matching set, or across
all printings when the set is unknown. An image-only fallback uses the usual printing id and
omits the set and number. The raw number can still be shown when there is no printing id.

The cost of a scan grows with the frame's pixels and with every retry.

- **Model.** `Anthropic:Models:CardVision` (`AnthropicModels`, validated at start, #72).
- **Frame.** `CardScanImage` decodes the base64 and sniffs the bytes with `ImageSniffer` (the
  reader the avatar gate uses). JPEG, PNG or WebP only, at most 1 MB decoded and 1,568 px on
  either edge. Past a cap: 413, detail "The image must be 1 MB or smaller." or "The image must be
  1568 pixels or smaller on its longest edge."; not base64 or not a readable image: 400. The
  model is told the sniffed type, so the request carries no `mediaType` (an old client's is
  ignored).
- **Retries.** `CardVisionService.MaxRetries` is 1, so a scan makes at most two requests, but on
  refusal Anthropic can run a second model once within each request and bill for both models.
  `AnthropicResilience` reads `AnthropicRequest.MaxRetries` per request. Every other caller
  keeps the pipeline's three retries. Only transient answers (429, 529, 5xx, a timeout, a
  dropped connection) are retried; any other 4xx is one call and a 502.
- **Client.** The scanner shrinks the camera frame to 1,568 px and JPEG under 1 MB before upload
  (mtg-client `ScanFrameService`, through `utils/avatar-image.ts` `encodeWithin`).

Tests: `CardVisionCostTests` (real `AnthropicApi` client and pipeline, scripted socket),
`CardScanImageTests`, and the scanner rows of `RequestBoundsEndpointTests`.

## Commander pairs and legality (#129)

The game lobby reader (GameLobbyDecks), CommanderDeckAdmission and CommanderDeckValidator were
removed with the rules engine. Their checks live on as `CommanderDeckLegality`, reported on the
deck itself (see "Deck legality" above) instead of at a game's door.

Collections carry nullable SecondaryCommanderOracleId (migration
20261022224115_AddSecondaryCommander). Deck list/detail responses and create/update requests
carry the field; null in an update clears it and an update that omits it keeps it (see
`PUT /api/decks/{deckId}`). The pair is judged by `CommanderPairPolicy` (Partner variants,
reciprocal named partners, Backgrounds, Doctor's companion). A deck with an incompatible pair
can still be saved. The verdict checks `IncompatiblePair` independently of the format's pool.
A matching pair with a banned partner still makes the deck illegal through that card's `Banned`.

### Choosing commanders (#239, #250, #858)

`GET /api/cards/search` returns `commanderFormats` on each card. The owner's deck detail
and deck row changes also include it in resolved `cardDetails`. It is a computed array of
the formats in which the card can lead a deck on its own, card pool included, for example
`["commander","brawl"]`, `["commander"]`, `["brawl"]` or `[]`.
Other card answers omit it. A missing field on an older response means unknown.
The field is never saved or required on a write.

`CommanderRules.IsCommanderEligible` checks the front face. A legendary creature,
Vehicle or Spacecraft with a power/toughness box qualifies (only Spacecraft need
the box, CR 903.3). Explicit permission in rules text also qualifies (CR 903.3a), as does
Grist, a creature card off the battlefield. A Background that is not a creature needs a
chooser (CR 702.124k). Faceless One is a creature, so it leads alone too.
Brawl adds legendary planeswalkers (CR 903.12a, 903.12c). Tokens never qualify.
A meld result never qualifies (CR 712.4b); its parts are judged as usual.
There is no search filter for the mark. A Find Commander search must send the format filter
with its type filter (`t:legendary f:commander`, or `t:legendary f:brawl`) and then keep the
cards marked for that format; without the format filter its totals are wrong.
The mark and the partner search require `legal` in the format's pool (`commander` or
`standardbrawl`). For a single commander, the deck verdict includes the Commander pool in
eligibility. Brawl judges the designation separately from the card's pool status.

**GET `/api/commanders/{oracleId}/partners?format=commander&q=tym&limit=20&offset=0`**
requires authentication. Supply the first card's Oracle ID (GUID) and `format`
(`commander` or `brawl`). Optional `q` is a literal name substring, ignoring case and accents
(up to 200 characters, blank means all). `limit` is 1–60, default 20. `offset` is
0–10000, default 0. Invalid filters return 400, a malformed or unknown ID returns
404 and a catalogue still loading returns 503. No deck or remote card lookup is involved.

The response is `{ canPair: boolean, total: number, cards: CardDto[] }`.
`canPair` means at least one compatible card in the format's pool exists before filtering or
paging. Both commanders must be in that pool.
A commander with no partner returns `{"canPair":false,"total":0,"cards":[]}`.
`total` counts name matches before paging. A reciprocal named partner comes first,
then matching ability groups in rules-text order, alphabetical within each group.
Use the results directly, including Backgrounds whose solo designation is empty.

The local catalogue indexes partner roles on each rebuild. Search and deck checks
share `CommanderPairPolicy`. Both cards must qualify independently except for the
legendary Background enchantment paired with a chooser (either storage order,
CR 702.124k). Partner variants must match, named partners must be reciprocal, and
a Doctor's companion requires a creature with exactly the Time Lord and Doctor
creature types (CR 702.124f–j, 702.124m).
