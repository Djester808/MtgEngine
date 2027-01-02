# Life Counter

A counter for a game of Magic played with real cards, on a real table, by up to eight
people sharing one device. It lives under **Tools** (`/tools/life-counter`): it is a phone
lying next to a game nobody's software is refereeing, not software that plays the game.

Read this before changing `LifeMatchService`, `MatchesController`, `SeatTokensController`,
`SeatUsernameLimiter`, `TokenService`, or the client's `tools/life-counter` components.

## The one rule this feature is built around

**A seat counts towards an account only when that account signed in at that seat.**

The device is shared and the request that files a game is a claim by whoever is holding the
phone. If that claim were believed, anyone could write losses onto a stranger's record — so
`LifeMatchSeat.UserId` is set from a **token the seat's own player produced**, never from a
user id or username in the request body. A seat without a token is stored as a guest: a
display name, `UserId = null`, and no effect on anybody's standing.

What this does and does not buy:

- A player who never signs in on your device cannot have anything written against them.
- A fabricated match can still distort **the fabricator's own** numbers. That is unavoidable
  for a self-reported tally and is why this record is deliberately separate from the
  profile's derived stats — it is "games this person told us about", not a ladder.

### Seat tokens — a proof, not a session

The device belongs to whoever opened the app. A seat sign-in must leave that person's
session exactly as it was, so a seat does **not** sign in through `POST /api/auth/login`
(that sets the device's refresh cookie, and the owner's next silent refresh used to sign the
app in as the seat's player). Tabs share one `compleat_refresh` cookie. A tab can pass
`expectedAccountId` on refresh to refuse another account's cookie without changing it
(see [Sharing a browser across accounts](USER_PROFILE_FEATURE.md#sharing-a-browser-across-accounts-1209)).
A seat calls `POST /api/auth/seat-token` and gets a **seat token**:

| | Access token | Seat token |
|---|---|---|
| Minted by | login / register / refresh | `POST /api/auth/seat-token` |
| Audience (`aud`) | `compleat-api` | `life-match` |
| Lifetime | 15 minutes, renewed by the refresh cookie (a Development run may set `Jwt__AccessTokenMinutes`, 1 to 480; every other environment ignores it) | until its game is filed, at most **12 hours** |
| Cookie / `AccountSession` row | yes | **none** |
| Server state | the session family | a `LifeSeatToken` row (`jti`), spent or revoked |
| Accepted by | every `[Authorize]` endpoint | **only** as a seat proof inside `POST /api/matches` |

The bearer middleware validates the audience, so a seat token is a 401 everywhere — including
`GET /api/matches/me`. `SeatTokenService` reads seat proofs and validates the reverse way:
an app access token is **not** accepted as a seat proof, even for the same person, because it
is a full-account credential. Both pin `ValidAlgorithms` to HS256 so a token declaring
`alg: none` is not taken on its own word. Neither gets clock skew: a seat token at 12h01m is
refused.

A seat token stops working when any of these happens: its game is filed (filing **spends**
every seat token it used, in the same transaction as the game), the seat signs out
(`POST /api/auth/seat-token/revoke`), twelve hours pass, the player changes their password or
signs out everywhere (`TokenVersion`), or the account is deleted (deletion removes its rows; a hard-deleted user row cascades).
`LifeCounter:SeatTokenLifetime` can shorten the twelve hours (useful for trying expiry by
hand); a value above twelve hours fails at startup.

Because a seat token cannot authenticate a request, `POST /api/matches` is
`[AllowAnonymous]`: four friends around somebody's phone, its owner signed out, two of them
signed in at their own seats, is the normal case and must not need a third login. The game is
recorded by the app's own user when there is one, else by the first signed-in seat; a table
with neither is a 401. A bearer that was sent and failed is also a 401 (not "nobody"), so an
owner whose fifteen-minute token lapsed mid-game is refreshed rather than the game being filed
under a seat player.

An unusable seat token is a **400, not a downgrade to guest**. Silently dropping the
attribution is the worse failure: the player watches themselves sign in, wins, and finds
nothing on their record with nothing having reported a problem. The ProblemDetails carries
`seat` (zero-based, in the order sent) and the message names the seat number, so the client
signs that one seat out and opens its sheet on the sign-in. The game stays on screen, unfiled.

Filing is **idempotent**: the client sends a `clientMatchId` per game, and a second filing with
the same id returns the first one (the same `MatchRecordedDto`) instead of a copy — so a retry
after a lost response does not hit the spent tokens and does not double-record.

The id is not a way to read or overwrite a filed game. On a used id the filer is worked out
first, exactly as filing does it (the app's user, else the first signed-in seat): nobody is a
401 that reveals nothing. The retry's seat sign-ins were spent by the filing it repeats, so they
are *identified* (`ISeatTokenService.IdentifyAsync`: our signature, a seat token, unexpired, row
present, token version unchanged — spent or withdrawn is fine) rather than read as live proofs.
The stored game comes back only when that filer recorded it **and** the request is the same game:
starting life, and every seat's number, name, result, loss reason, final life and account. A
different filer or a different game is a **409**, so a new game is never silently dropped.

Two requests filing at once end in the same check, wherever the second one lands: after the first
spent the sign-ins but before this one read them, before this one spends them, or on the unique
game id. The same game gets the stored one back instead of "sign in again"; a different game that
lost its sign-ins is a 400 naming the seat, or a 409 if it had already read them.

### Where the client keeps them

**Seat sign-ins live in `sessionStorage`** (`mtg.life-counter.seat-sign-ins.v1`), never in
`localStorage` with the rest of the table. A reload of the tab mid-game keeps every seat; closing
the tab or browser drops them. A sign-in past its `expiresAt` is dropped on reload. The table
state in `localStorage` is written with every seat's `account` set to null. After a game is
filed, every seat whose token it spent is signed out (`spendSignIns`); a rematch therefore asks
the players to sign in again — the owner's decision that a seat sign-in lasts one game.

## What gets tracked, and the rule that says so

The counter exists for the second half of CR 104.3 — a game is lost four ways and only one
of them is the life total.

| Number | Rule | Ends the game at |
|---|---|---|
| Life | CR 104.3b / 704.5a | 0 or less |
| Poison counters | CR 104.3d / 704.5c / 122.1f | 10 |
| Commander damage, **per commander** | CR 104.3j / 903.10a | 21 |
| Energy `{E}` | CR 107.14 | never — a resource |
| Experience | CR 122.1 | never — a resource |
| Rad | CR 122.1i / 728.1 | never, but it mills and drains |
| Ticket `{TK}` | CR 107.17 | never — a resource |

Three of those the counter works out for itself, because it holds the figures. The rest —
drawing from an empty library (CR 704.5b), an effect (CR 104.3e), conceding (CR 104.3a) —
are declared by the player and stored as `MatchLossReason`.

Two things every hand-rolled tracker gets wrong, both pinned by tests:

- **Commander damage is damage.** Seven from a commander is seven off the life total *and*
  seven on that commander's tally (CR 903.10a). `adjustCommanderDamage` does both, and
  clamping the tally at zero adjusts the life by the amount actually applied, not the
  amount asked for.
- **Poison is not.** Infect and toxic deal poison counters *instead of* life loss
  (CR 702.90b), so poison never touches the life total.

Partners get two commanders, counted separately (CR 702.124d): 20 from each is 40 damage
and not a loss. Dropping a player back to one commander deletes every other seat's tally
for the second one, in the same commit as the count — a hidden number that still counted
towards 21 would be worse than a lost one.

## Model

`MtgEngine.Domain/Models/LifeMatch.cs` — `LifeMatch` (when, starting life, who filed it) and
`LifeMatchSeat` (seat number, optional `UserId`, display name, won, `MatchLossReason`, final
life). `LossReason` is stored as its **name** via `HasConversion<string>()`, so a raw dump
stays readable and reordering the enum cannot silently rewrite history.

Two unique indexes: `(MatchId, Seat)`, and `(MatchId, UserId)` filtered to non-null — the
second is what stops a record being padded by seating one account twice.

`LifeSeatToken` (`LifeSeatToken.cs`) — one seat sign-in: `Id` is the token's `jti`, with `UserId`,
`CreatedAt`, `ExpiresAt` and `RevokedAt` (stamped when spent or withdrawn). Account deletion removes them;
`CacheCleanupWorker` deletes rows past `ExpiresAt`. `LifeMatch.ClientMatchId` has a unique filtered
index so one counter game is one stored game.

Migrations: `20260822154101_LifeCounterMatches`, `20261213182758_LifeSeatTokens`.

## Endpoints

| Endpoint | Notes |
|---|---|
| `POST /api/matches` | `[AllowAnonymous]`. `RecordMatchRequest`: 2–8 seats, at most one winner, a seat token per signed-in seat, and `clientMatchId`. Returns the usernames actually credited, so the client can say who was banked and who stayed a guest. Rate-limited under `seat-auth`. |
| `GET /api/matches/me` | `[Authorize]` (access token only). `PlayerRecordDto` — played/wins/losses over **all** rows, plus the last `RecentMatches` (20) games. |
| `POST /api/auth/seat-token` | `SeatTokenRequest` (username or email, password) → `SeatTokenResponse` `{ token, username, expiresAt, record }`. Rate-limited under `seat-auth`, not `auth`, and per name. Sets no cookie, opens no session. The record comes with it because the seat token cannot read it. |
| `POST /api/auth/seat-token/revoke` | `{ token }` → 204, always. Holding the token is the authority to withdraw it. Rate-limited under `seat-auth`. |

The caller need not be seated — one person holding the phone for the table is the normal
case. `StartedAt` is believed only if it is in the past and within `MaxBacklog` (2 days);
anything else becomes now.

Seat sign-in shares the password check with login (`AccountManagementService
.VerifyCredentialsAsync`, including the dummy hash for unknown accounts), so there is still one
credential check to get right. It does **not** share login's `auth` rate limit: seat sign-in,
sign-out and filing count against `seat-auth` (per IP, see README "Rate limits"), so a full table
cannot lock the owner out of login.

A seat sign-in is also counted per **name typed**, across every address (`RateLimiting:SeatUsername`,
10 a minute), which bounds guessing one player's password through the seat sign-in from many
addresses. App login checks the same password and has only its per-address limit; nothing there
counts per name yet (#34). Right and wrong passwords both count, and so does a name with no
account, so the 429 reveals nothing. Two consequences: a username and the same account's email have
a budget each, and a stranger can hold a name's seat sign-in shut for up to a minute at a time, and
can repeat that without a pause. That player can still sit as a guest, and their login to the app
is not affected.

The seat endpoints are in `SeatTokensController`, apart from `AuthController`, so app login does not
depend on the life counter. Their paths are unchanged.

## Client

| File | Role |
|---|---|
| `models/life-counter.models.ts` | The counter kinds and their rules, in one table the UI reads from. |
| `tools/life-counter/life-counter.service.ts` | **All** the state and every rule. Pure, signal-based, unit-tested without a DOM. |
| `tools/life-counter/life-counter.component.*` | Setup, the grid, the result. |
| `tools/life-counter/player-panel/` | One seat: the tap zones, the chips, the gain/loss animation. |
| `tools/life-counter/seat-sheet/` | Counters, commander damage, backdrop, sign-in, leaving by hand. |
| `tools/life-counter/background-picker/` | Card art or a picture off the device. |
| `services/match-api.service.ts` | `/api/matches`, and the seat sign-in and sign-out (`/api/auth/seat-token`). Never `AuthService`. |
| `tools/tools-hub/` | `/tools`. |

**No route guard, deliberately.** The whole point is four people at a kitchen table with
nobody signed in; a guard would put a login form in front of a screen whose job is to work
without one. Card-art search is the one thing that needs an account (`/api/cards` is
`[Authorize]`), so the picker offers the device instead when there is no session.

### Storage

`localStorage`, split in two on purpose:

- `mtg.life-counter.state.v1` — the table **with the pictures stripped out**, rewritten on
  every tap.
- `mtg.life-counter.art.v1.<seatId>` — one backdrop, written only when it changes.

Eight backdrops inline would mean re-serialising well over a megabyte on every single life
tap. Backdrops are downscaled to 640px / 180 KB by `utils/avatar-image.ts` — the same
`prepareImage` the avatar upload uses, which is why it takes its limits as arguments and is
named for images rather than avatars. A quota failure surfaces a warning rather than losing
the picture silently.

A stored table is read back **partially typed**: it was written by whatever version of the
counter the browser last ran, so missing counter kinds are filled from a blank seat rather
than left as `undefined` in an arithmetic path.

### Layout

Panels are dealt into a grid: one column for a duel on a phone, two for anything else,
wider only above `$bp-nav`. Below `$bp-nav` the rows in the top half are rotated 180° so the
players across the table read their own totals the right way up — the tap zones rotate with
the content, so the half by each player's left hand still takes life away. It is a switch
(`Face across`) and not a rule, because a desktop monitor stands up and two upside-down
panels on one is nonsense.

Capture harness: `shoot.js` routes `tools` and `life-counter` (both anonymous, since the
counter must be measured without credentials), and `shoot-states.js` states `tools-hub`,
`life-counter-setup`, `life-counter-2`, `life-counter-8`, `life-counter-seat-sheet`,
`life-counter-commander-damage`, `life-counter-seat-tab` and `life-counter-backdrop`. The
eight-player state reports the smallest rendered life-total font size: the table divides its
height rather than scrolling, so "nothing overflowed" is not the same question as "this is
still readable". `life-counter-seat-tab` signs a seat in when `e2e/.env` has credentials, so
the record block is captured; without them it still captures the same tab signed out.

Each of those states **clears localStorage and deals a fresh table through the setup form**
(`dealTable` in `shoot-states.js`). Without it the second state in a run opens onto the
table the first one left behind and never sees the form — which is the counter working
correctly, and is exactly how three of these states failed the first time they were driven.

## Boundary with profiles

This feature **does not touch** `ProfileService` or the profile DTOs. A self-reported tally
is not the same kind of fact as "how many decks this person has built", and putting it on a
public profile would need a decision about whether an unrefereed number belongs there.
`GET /api/matches/me` is owner-only for the same reason. If it ever does reach a profile,
`USER_PROFILE_FEATURE.md` is the document that has to say so.
