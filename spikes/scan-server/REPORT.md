# Scan session: the server side

Design report. No product code, no migration. Read from commit `229c01a`; paths are under `MtgEngine.Api/`.
The measuring code is in this folder (see the end). Nothing here called a paid model or used a key.

## Decisions

| | Decision |
|---|---|
| Filing | A new call that **adds** up to 500 scanned lines, built on the import path. One transaction, one Undo. |
| Sent twice | The phone makes a batch id. The server keeps a receipt for it for 30 days. |
| Bad lines | Good lines are filed. Each bad line comes back with its id and a reason and stays in the session. |
| Matching | A free match call: set + number, then name with reading mistakes, then picture fingerprint. |
| Paid call | Last resort only, started by the player. 50 a day per user and a daily limit for the whole app, both in the database. |
| Session | On the phone only in version 1. It does not move to another device. |
| Context | The match answer carries price, finishes, "you own N" and "needed by". One query for the whole request. |

Questions for the owner are at the end of each section that has one, marked **Owner**.

## What was measured, and how far to trust it

- One machine: 4 cores, 16 GB, .NET 10, SQLite file, the real API pipeline in one process. Times are medians. A phone network is not included.
- **The card data is made up.** `api.scryfall.com` and `cards.scryfall.io` are blocked here, so the real bulk file could not be read. I copied the shape of the one real row in the repository's tests (about 5 KB) to 35,000 cards and 110,000 printings. The number of printings is an assumption. The code notes about 35,124 real cards (`Services/BulkDataService.cs:88`).
- **Recognition was not tested.** Made-up names get made-up reading mistakes, and fingerprints are random bits. Times and sizes are useful; hit rates on real photos are unknown.

## 1. What exists, and what is missing

| Need | Today | Use as it is? |
|---|---|---|
| Many cards in one transaction | `Services/CollectionImportService.cs:362` plans, `:479` applies, one save | Almost. It **sets** counts (`:536-537`); a scan must **add**. |
| One Undo for the batch | `Services/CollectionMutationUndoService.cs:75` `RunImportAsync`: one hour, no cap on cards | Yes. Undo is refused as a whole if any of those cards changed since (`:136`). |
| Safe after a lost answer | Nothing for cards. The pattern exists for games: `Services/LifeMatchService.cs:119,157,243` with a unique index at `Data/MtgEngineDbContext.cs:456` | Copy the pattern |
| Location | Import creates places by name (`CollectionImportService.cs:517`). Ownership check at `Services/StorageLocationService.cs:105` | Yes, but a place belongs to the **row**, not the copy |
| Finish | Checked against the printing at `CollectionImportService.cs:381` and `Services/CollectionService.cs:304` | Yes |
| Condition | On import lines (`CollectionImportService.cs:402`). **Not** on the single add (`Dtos/Dtos.cs:209`) | Yes, but there is one per finish per row |
| Language | On both paths, and part of the row's key | Yes |
| Price at adding | Set when the row is made (`CollectionImportService.cs:528-530`) and per finish (`:540`) | Yes. More copies of a finish already held keep the old price. |
| Collection or trade target | `CollectionImportService.cs:52` | Yes |
| Wishlist target | Allowed, without a place (`:497`) | Yes |
| Deck target | Refused with 404 (`:55`). Single add works and writes deck history (`CollectionService.cs:415`) | No. Later story. |

Missing: adding instead of setting, a receipt, an answer per line, a deck target, and different conditions for copies of the same printing.

**Why not the single add in a loop.** The client can already do that, but it is slow and has no common Undo:

| Rows of other users in the database | My collection | One add over HTTP | The add and its Undo alone |
|---:|---:|---:|---:|
| 0 | 1,000 | 91 ms | 10 ms |
| 0 | 10,000 | 493 ms | 9 ms |
| 100,000 | 1,000 | 195 ms | 7 ms |
| 200,000 | 1,000 | 333 ms | 6 ms |
| 200,000 | 10,000 | 593 ms | 6 ms |

Two causes. Every add answers with the summary of the whole collection (`Services/CollectionCardChanges.cs:19`). And the read behind it slows down **with the cards of all other users**: for `Include(c => c.Cards)` at `CollectionService.cs:158`, SQLite's query plan builds the card rows of every live collection first (`MATERIALIZE`) and then picks one. The query filter at `Data/MtgEngineDbContext.cs:147` adds the join that leads to this. With 200,000 foreign rows the read took 317 ms for 1,000 cards; the same data as two queries took 7 ms. The collection page uses the same read, so this is worth fixing now, without the scanner (story 1).

**Recommendation:** use the import path, not the single add. **Owner:** may copies of one printing in one box have different conditions? Today they cannot; that needs a data model change and is not in these stories.

## 2. The batch call

`POST /api/collections/{id}/scan-batches`

```json
{ "batchId": "guid made by the phone",
  "lines": [ { "lineId": "guid", "scryfallId": "guid", "language": "en", "finish": "foil",
               "quantity": 1, "condition": "NM", "location": "Box A" } ] }
```
```json
{ "copies": 19, "created": 12, "updated": 7, "replayed": false,
  "refused": [ { "lineId": "...", "reason": "finish" } ],
  "kept":    [ { "lineId": "...", "field": "condition" } ] }
```

- **Limits:** 1 to 500 lines, 1 to 99 copies a line. 500 lines are 89 KB, so a body limit of 256 KB is enough. The import's limit of 5 calls a minute (`RateLimiting/RateLimitingOptions.cs:27`) is too tight for small batches and retries. Give it its own policy: 20 a minute per user.
- **Undo** uses the same headers as today.
- **Sent twice:** a receipt with unique (user, batch id), a hash of the request, the answer and the Undo token. Same id and same lines: the first answer again. Same id, other lines: 409. A late repeat after Undo does not add the cards again.
- **The receipt must be written in the same transaction as the cards.** Undo tokens cannot serve as receipts, because they are deleted after they expire. `RecordAsync` makes its token *after* the change (`CollectionMutationUndoService.cs:96,102`), so it needs a small change: make the id first and hand it to the callback. The prototype writes the token in a second step; a crash in between would lose the token, not the cards.
- **Bad lines:** `unknownPrinting`, `finish`, and in the product also `tooManyCopies` (9,999). The import refuses the whole file on a bad line (`CollectionImportService.cs:377,414`). That is right for a file, wrong for 200 cards already back in the box. The refused lines are corrected and sent under a **new** batch id.
- **Kept details:** one scanned copy must not rewrite the condition or place of copies already in the row. The server keeps the old value and says so in `kept`.
- **No collection summary in the answer.** The client reloads it once.

**Reuse the import path? Yes.** Plan, save, locations, prices, history and Undo are used unchanged. New are only the receipt, the split into good and bad lines, and "held + N" inside the transaction. The prototype is about 130 lines (`ScanBatchPrototype.cs`). Do not add an `add` switch to the public import call: its preview, its row check (`Seen`) and its all-or-nothing answer belong to files.

Measured on a collection of 10,000 rows, half of the lines already held. Milliseconds, median of 5:

| Lines | Import (sets) | **Batch (adds)** | Sent again | Undo | Undo record |
|---:|---:|---:|---:|---:|---:|
| 20 | 53 | **70** | 6 | 61 | 270 KB |
| 100 | 71 | **268** | 5 | 150 | 415 KB |
| 500 | 205 | **340** | 7 | 502 | 931 KB |

The 100-line batch figure moved between 99 and 289 ms across runs; treat it as "0.1 to 0.3 s". One card at a time, in a database with up to about 330,000 card rows, took 8 to 10 s for 20 cards, 64 to 68 s for 100, and **492 and 525 s for 500** (two runs of one pass each, with other work on the machine for part of the time). Story 1 alone would remove a large part of that.

Checked by running (`rules`): adding 1 to 3 gives 4 while the import gives 1; the same request eight times at once adds one copy; eight different batches at once add eight; the repeat after Undo adds nothing; a row without a printing is pinned, not doubled; Undo after a newer change gives 409. And today's single add, sent twice after a lost answer, leaves **two** copies.

## 3. Match without AI

`POST /api/scan/match`, 1 to 20 items, each with any of: set + number + language; name; fingerprint (32 bytes) with the version of its method. The answer has up to 5 printings per item, best first.

**In the bulk file already:** `set`, `collector_number`, `lang`, `finishes`, `prices`, `illustration_id`, `image_status`. The loader does not read `illustration_id`, `printed_name`, `lang` or `image_status` into the card model (`Services/ScryfallPrintingMapper.cs`).

**To add:**

| Lookup | Built in | Memory | Time per question |
|---|---:|---:|---:|
| Set + number | 38 ms | 4.7 MB | under 0.001 ms |
| Name with mistakes (three-letter pieces, then edit distance) | 184 ms | 6.6 MB | 1.6–3.0 ms, 95% under 6.1 ms |
| Fingerprint, 256 bits, one per picture (55,749) | 5 ms | 1.8 MB | 0.14 ms |
| Fingerprint, one per printing (110,000) | 13 ms | 3.5 MB | 0.56 ms |
| *For comparison: today's loader* | *8.1 s* | *480 MB* | |

So about 13 MB on top of 480 MB. Comparing with all fingerprints is fast enough; no search tree is needed. Build the indexes with the catalogue snapshot (`BulkDataService.cs:38-86`), so that all change together.

Names, 2,000 tries for each row, made-up names and mistakes:

| Mistakes | Right card first | Called sure | Sure but wrong |
|---:|---:|---:|---:|
| 1 | 99.0% | 96.5% | 0.10% |
| 2 | 98.4% | 91.3% | 0.00% |
| 3 | 96.9% | 78.2% | 0.10% |
| 5 | 93.4% | 42.6% | 0.10% |

"Sure" means a likeness of at least 0.80 and a lead of at least 0.10. Real names are more alike than mine, so set these limits again with the real file.

**Confidence** is a word with its evidence, not a made-up percentage:

- `sure`: set + number found **and** the name or picture agrees; or only one printing is possible.
- `likely`: set + number alone, or a sure name with several printings.
- `unsure`: everything else. Never filed without the player's choice.

Facts that shape this:

- A name gives a card, not a printing. The same picture is often used in several printings, so a fingerprint alone cannot decide the printing either. **Set + number is the only evidence that can.**
- Keep letters in numbers. Today's scan cuts "82a" to "82" (`Services/CardVisionService.cs:223`), so two printings can look the same.
- Only English rows are loaded (`BulkDataService.cs:1971,2063`). Language does not change the printing found; it goes on the collection row. A name printed in another language, or a printing that exists only in another language, will not match until `all_cards` or at least `printed_name` is read. Set + number still works for most of them.
- Tokens are skipped (`BulkDataService.cs:1936`). Answer `unsure`, not a wrong card.

**The fingerprint index**

- **Build:** a separate command-line tool on a nightly job, not the API. It needs every picture and an image decoder; the solution has no decoder today. First run: one small picture for each `illustration_id`; later only new ones. Check Scryfall's rules on bulk picture downloads first; I could not.
- **Store:** never-changing files, `cards-{method}-{number}.bin`, next to the bulk files or in object storage. No database.
- **Version:** method version + build number. If the method changes, old fingerprints are worthless: full download.
- **Serve:** `GET /api/scan/index` gives the current version, size and SHA-256. The files have a permanent cache header. The phone asks for changes from its version; if that is older than 30 builds, it takes the full file.
- **Phone and server must compute the same fingerprint.** Share a set of test pictures with the expected bits in both repositories.

| Download, with Brotli | Size |
|---|---:|
| Full: ids, sets, numbers, names, fingerprints | **4.2 MB** (5.5 MB plain) |
| Full without fingerprints | 2.3 MB |
| Changes, 50 printings | 4 KB |
| Changes, 300 printings | **20 KB** |
| Changes, 1,500 printings (a very large release) | 93 KB |

Ids are 16 random bytes each, about 1.7 MB of the full file. If size matters, send row numbers instead and let the server turn them into ids. Prices are not in the file: they change every day and come with the match answer.

**Recommendation:** build set + number and name first. Build the fingerprint index only after the phone spike shows a hit rate on real photos that is worth it.

## 4. The paid call, last resort only

**Today:** 20 calls at once, then 10 a minute per user (`RateLimitingOptions.cs:38`), up to two model calls a scan (`CardVisionService.cs:68`), no daily limit, and counters in memory that a restart clears.

**Cost by the token rules.** Tokens of a picture = ⌈width/28⌉ × ⌈height/28⌉. Prices $2 in / $10 out per million tokens for the configured model (`appsettings.json`, role `CardVision`), published prices as of December 2026. The prompt is taken as 500 tokens (estimated, not counted). Thinking is billed as output, up to 2,048 tokens (`CardVisionService.cs:84`), and real output was not measured, so three cases:

| Picture sent | Picture tokens | 150 out | 600 out | 2,048 out (limit) |
|---|---:|---:|---:|---:|
| 1568 × 1568, largest allowed | 3,136 | $0.0088 | $0.0133 | $0.0278 |
| 1568 × 1176, a usual frame today | 2,352 | $0.0072 | $0.0117 | $0.0262 |
| **750 × 1050, card only** | **1,026** | **$0.0046** | **$0.0091** | **$0.0235** |
| 500 × 700, card only | 450 | $0.0034 | $0.0079 | $0.0224 |

Calculate with **about 1 cent a scan**, 3 cents at worst, double if the retry is billed too. Output costs more than the picture, so cropping alone saves only 20–35%. The saving comes from **not calling**. The server already logs the tokens used (`Services/AnthropicClient.cs:549`); a few real scans from that log would replace the guess on output.

- **Limit:** 50 a user in 24 hours. Worst case $1.39 a user and day. Under today's limits one account can make 14,420 calls a day, in theory $400. Add a limit for the whole app (say 1,000 a day, $28 at worst), because accounts are free to make.
- **Count in the database, before the call,** in one statement that only succeeds under the limit. Reading and then writing, as the report limit does (`Services/ContentSafetyService.cs:50-51`), lets parallel requests through. Give the count back only if the provider was never reached. Over the limit: 429 with the time it opens again; the scan stays in the session for choosing by hand.
- **The phone sends** only the cropped card, 750 × 1050 JPEG, after the match call answered `unsure` and the player tapped "Ask AI". Never automatically. Lower the edge limit of 1,568 px (`Services/CardScanImage.cs:25`) once old clients are gone.
- **Kept:** nothing of the picture, as today. Counter only: user, day, number. Today the name the model read goes to the log (`CardVisionService.cs:164,193`); log that it failed, not the text.
- The model's answer goes through the same match as everything else.

**Owner:** the two limits. A smaller model would cost about a twentieth ($0.0005 at 600 out); whether it reads cards well enough needs a paid test.

## 5. Where the session lives

| | Phone only | Server too |
|---|---|---|
| Closed tab, crash | Yes (IndexedDB, saved after every scan) | Yes |
| Lost connection | Yes, keep scanning, match later | Only with a copy on the phone as well |
| Change of device | **No** | Yes |
| Work | Client only | Table, 4 calls, merging two devices, cleanup, account export and deletion |
| Privacy | Nothing leaves before filing | Unfiled scans on the server |
| Risk | The browser may delete storage | Two devices change or file the same session |

**Choice: phone only.** The server version needs the phone copy anyway, so it can come later without waste. A session takes minutes; the real loss is a closed tab.

- Save after each scan: line id, chosen printing, candidates, finish, language, condition, quantity. Keep a cropped picture only until the line is decided.
- Save the batch id **before** sending. After a crash send the same batch again; the receipt makes that safe.
- Ask for permanent storage (`navigator.storage.persist()`). Some browsers delete data of sites not used for a while; say "12 cards not filed yet" on the scan page.
- Tie the session to the account, and ask before signing out.
- To change device: file what is there. Filing is cheap and can be undone.

**Owner:** is "no change of device" acceptable? If not, add story 10.

## 6. Finishes, price, owned, needed

**#265 is done on the API side.** Printings carry `finishes` (`Dtos/Dtos.cs:604`), and add and import refuse a wrong one (`CollectionService.cs:304`, `CollectionImportService.cs:381`). Unknown finishes (null) are let through; do the same. I did not look at the client.

Put everything into the match answer:

```json
{ "lineId": "...", "confidence": "sure", "evidence": ["setNumber", "name"],
  "candidates": [ { "scryfallId": "...", "oracleId": "...", "name": "...", "set": "...", "number": "82a",
      "finishes": ["nonfoil", "foil"], "prices": { "usd": 1.2, "usdFoil": 3.4 },
      "owned": { "thisPrinting": 1, "card": 3 } } ],
  "neededBy": [ { "kind": "deck", "id": "...", "name": "Elves", "missing": 1 } ] }
```

- **Prices** come from the catalogue in memory: no query.
- **Owned and needed:** one query over the user's rows for all cards in the request. For a user with 13,200 rows (30 decks, 1 wishlist): **2.7 ms for 20 cards, 5 ms for 95, 14 ms for 440.**
- The rules exist but are private and read everything: `Services/WishlistService.cs:55` (decks, without the maybeboard) and `:66` (owned, without decks and wishlists). Give them a list of cards and use them from both places, so that "needed" means the same everywhere.
- Not today's calls: `GET api/collections/owned` sends 1,650 KB for 10,000 rows, and `POST collections/{id}/rows` covers one collection and 100 cards (`Services/CollectionReadService.cs:14`).
- The server does not know the unfiled cards. The phone adds them: "you own 3, and 1 in this session".
- This is the user's own data: `Cache-Control: no-store`.

## 7. Security

| Risk | Answer |
|---|---|
| Running up the AI bill | Daily limits in the database, per user and for the app (section 4) |
| Flooding the match call | Signed-in only, 20 items, name at most 200 characters, 16 KB body, own policy (60 at once, then 30 per 10 s). The name search costs about 3 ms of CPU, so 20 names are about 60 ms |
| Flooding the batch call | 500 lines, 256 KB, 20 a minute. An Undo record is up to 0.9 MB: at the full rate that is about 1.1 GB in the hour it lives. **Limit to 20 open batches a user, or drop the oldest Undo** |
| Receipts filling the disk | Small; delete after 30 days in the existing cleanup |
| Somebody else's collection | Import answers 404 (`CollectionImportService.cs:55`); receipts are read by user **and** id |
| A large or harmful picture | Size and type are checked before the call (`Services/CardScanImage.cs`); the server never decodes it. Keep it so |
| Index files | Only names from the version list, never a path from the request; SHA-256 checked on the phone |
| One address for all users | Behind a proxy, limits by IP hit everybody together (#61). Use limits by user for the new calls |

**Text that reaches an AI prompt.** An attacker can print anything on a "card", or skip the camera and send any name.

- Scanned text must never be stored. The batch takes only a printing id; names come from the catalogue. Then **no scanned text can reach a prompt through the collection**.
- Today an unmatched model reading is sent back as `CardName` with `Verified=false` (`CardVisionService.cs:165-170`). It is a string to show, never a name to save.
- Synergy and mana tuning already replace names from the request with catalogue names (`Services/SynergyService.cs:186-200`, `Services/ManaFineTuneService.cs:63-72`).
- `Services/DeckSuggestionsService.cs:175` puts raw names into a **cache key**, against the rule in `CLAUDE.md`. I found no use in the prompt text. Small, separate fix.
- Free text that does go in: place names (64), notes. Show them as text; do not put them into a prompt. If that ever changes, use `Services/PromptFence.cs`.
- A picture can carry instructions to the vision model. It has no tools, and its answer only counts if the catalogue knows it, so the worst result is a wrong card that the player reviews.

## Stories, in order

S = up to a day, M = two to three days, L = a week. Estimates for a person, not measured.

**1. Reading a collection must not depend on other users (S, needs nothing).**
Accept: same answer as today; the query plan has no `MATERIALIZE` over all cards.
Red first: a test that captures the SQL of `GetCollectionAsync`, runs `EXPLAIN QUERY PLAN` and finds the scan over all collections.

**2. Undo id before the change (S, needs nothing).**
Accept: `RunImportAsync` hands the id to the callback; nothing else changes.
Red first: a row written in the callback with the id is there after success and gone after a failed save.

**3. Batch call, collection and trade (M, needs 2).** With migration, cleanup of receipts, own rate policy, limit on open Undo records, and `CARD_COLLECTION_FEATURE.md`.
Accept: section 2, for 500 lines.
Red first: 3 held + 1 scanned = 4; same request twice = one copy; eight at once = one copy; same id with other lines = 409; repeat after Undo adds nothing; one unknown printing among 20 files 19 and names the line; LP stays LP and is reported in `kept`; 501 lines = 400; a foreign collection = 404 and no receipt.

**4. Wishlist as target (S, needs 3).**
Accept: cards added without a place; a stated place is refused for the line, not the batch.
Red first: a wishlist batch with a place files nothing into a location and names the line.

**5. Match by set + number and by name (M, needs nothing).**
Accept: section 3 without fingerprints; indexes change together with the catalogue; added memory under 20 MB with the real file; limits for `sure` set with real names.
Red first: "082/280" finds 82; "82a" is not 82; a name with two mistakes finds the card; a card with two printings and only a name is not `sure`; an unknown name gives no candidate; 21 items = 400.

**6. Price, owned and needed in the answer (S, needs 5).**
Accept: one query for the whole request.
Red first: 20 items run one query on card rows; maybeboard copies are not "needed"; copies in a wishlist are not "owned"; another user's cards never count.

**7. Daily limit on the paid call (S, needs nothing; do it early).**
Accept: per user and for the app, kept over a restart, settable.
Red first: call 51 gives 429 and **no** model call; ten at once with one left make one call; a new process still refuses; the raw reading is not in the log.

**8. Scan session on the phone (L, client, needs 3, 5, 6).**
Accept: 20 cards, close the tab, reopen: 20 cards; file without a connection: sent later, once. Judged at 375 × 667.
Red first: reload after a scan keeps the line; a lost answer and a second send give one filed batch; refused lines stay in the list.

**9. Fingerprint index (L, needs 5 and a good result from the phone spike).**
Accept: tool, files, versions, changes; same test pictures give the same bits on both sides.
Red first: applying changes to build N gives exactly build N+1; an old method version gets the full file; a path in the version is refused.

**10. Later, only if wanted:** a deck as target (M, needs 3; one history entry for the batch, `CollectionService.cs:415`), sessions on the server (L, needs 8), other languages by name (M, needs 5).

Order: **1, 7, 2, 3, 5, 6, 8**, then 4, 9, 10. Stories 1 and 7 help today's app already.

## Open risks

1. Nothing was measured with real card data, real photos or the real server.
2. Real output tokens of a scan are unknown; the cost could be off by a factor of two either way.
3. Download rules for card pictures, and how many distinct pictures exist, are not checked.
4. One condition per finish and row: mixed conditions in one box cannot be stored.
5. Undo is all or nothing: one later change to any of the cards blocks it for the whole batch.
6. Browser storage can be deleted before filing.
7. The database connection is fixed to one SQLite file (`Program.cs:92`). Writes wait for each other; eight batches at once passed, more was not tried.

## Running the measurements

Needs the SDK from `global.json`. The project is not in the solution; it makes its own database and card files in the folder you name.

```bash
dotnet build -c Release spikes/scan-server/ScanServerSpike.csproj
```
```bash
dotnet spikes/scan-server/bin/Release/net10.0/ScanServerSpike.dll rules /tmp/scan-work
```

Instead of `rules` (7 s): `batch` (1 min), `single` (1.5 min), `catalogue` (45 s, 0.8 GB of files), `vision` (arithmetic only).
