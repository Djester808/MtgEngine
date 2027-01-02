# User Profiles

Accounts have a face: a self-authored profile (photo, name, tagline, bio, pinned
commander) and a derived one (what someone's decks, collection and comments say about
them). Public profiles are browsable without a login; the owner gets a superset.

Read this before changing `ProfileService`, `ProfileController`, `UsersController`,
`AvatarImage`, or the client's `user-profile` / `profile-edit` components.

## The one rule this feature is built around

**Counts are public. Money is not.**

A public profile says how many cards someone owns, how many decks they have built, what
they play. It never says what any of it is worth. Collection value is on
`MyProfileDto.privateStats`, returned only by `/api/profile/me`, and the public DTO has
nowhere to carry it — that is deliberate, so leaking it takes a schema change and not an
oversight. Publishing what a stranger's cards are worth advertises a target, and it is not
something a profile page should disclose on its owner's behalf.

The same instinct governs deck names: a public profile's "recently worked on" rail lists
**published decks only**. An unpublished deck is private work in progress. The owner's own
view (`includePrivateDecks: true`) lists everything.

## Model

Profile text lives on `User` (`MtgEngine.Domain/Models/User.cs`): `DisplayName`,
`Tagline`, `Bio`, `FavoriteFormat`, `FavoriteCommanderOracleId`, `ProfileUpdatedAt`,
`AvatarUpdatedAt`. All nullable — a profile nobody has filled in is the normal case.

Avatar bytes are a **separate table**, `UserAvatar`, keyed and foreign-keyed on `UserId`
with cascade delete. They are not columns on `User` because EF materialises every mapped
property of an entity it loads: a blob there would ride along on the login lookup, the
preferences read, and every profile projection that only wanted a username.
`User.AvatarUpdatedAt` mirrors the timestamp so building a profile — or a whole page of
them — never touches the blob table just to decide whether to emit a URL.

Migration: `20260818141952_UserProfiles`.

## Endpoints

### Public — `UsersController`, `[AllowAnonymous]`

Every endpoint here, and `GET /api/public-collections/{username}/summary`, is rate-limited per client IP under `public-read` (README "Rate limits"); past it, a 429 with `Retry-After`.

| Endpoint | Returns |
|---|---|
| `GET /api/users?limit=100` | `PlayerSummaryDto[]` — the community directory, most active first. Capped at `MaxPlayerLimit` (200). |
| `GET /api/players?q=&sort=decks&page=1&pageSize=20` | `PlayerPageDto` — the same directory, searched and paged (see "Community search"). |
| `GET /api/users/{username}` | `UserProfileDto` — the whole public profile. 404 via `ResourceNotFoundException` when no such user. |
| `GET /api/users/{username}/comments?page=1&pageSize=20` | `UserCommentPageDto` — comment history, newest first. `pageSize` clamped to `MaxCommentPageSize` (50). |
| `GET /api/users/{username}/avatar` | The image bytes, or 404. |

`UserProfileDto` embeds the first `EmbeddedCommentCount` (10) comments, so a profile load
is one request; the paged endpoint serves the rest.

### Community search (#143)

`GET /api/forum/search` and `GET /api/players` answer `{ total, page, pageSize, items }`. The
older `GET /api/forum` and `GET /api/users` keep their plain arrays. The player search sits
outside `/api/users`, where the next segment is always a username.

| Parameter | Forum | Players |
|---|---|---|
| `q`, up to 100 characters | deck name, author username | username, display name, tagline; never the email |
| `sort` | `newest` (default), `comments`, `cards` (main board) | `decks` (default), `comments`, `name` |
| `formats`, repeated, up to 10 of 40 characters | decks of any of these formats | not available |
| `page`, `pageSize` | default 1 and 20 | default 1 and 20 |

- `page` is pulled into 1–20,000 and `pageSize` into 1–50, and the answer says what was served.
  A longer `q`, an unknown `sort`, or too many, too long or blank `formats` is a 400.
- `q` is plain text, matched in SQL as a substring. `%`, `_` and regex characters mean
  themselves. ASCII letters match in any case. Other letters match as typed, or when they are
  all capitals or all small in the stored text, because SQLite's `lower()` only knows ASCII.
- Order is total, so a post or player does not repeat across pages: posts end on the newest
  and then the post id, players on the username.
- Forum search applies the visibility of the forum list, before counting and paging.
  `sort=comments` ranks by the comments this reader can see.
- The player search leaves out members the signed-in reader blocked. Its counts are the
  directory's public counts, so a member with `HideProfileDecks` shows and ranks with 0 decks.
- Signed out, the player search covers only the 200 players that `GET /api/users?limit=200`
  shows: the first 200 by decks, then comments, then username. Text, sort, pages and `total`
  all work inside that set, so no other search brings up a player outside it. Usernames are
  also sign-in names, so the whole directory is for members.
- There is no colour filter: a deck's colours come from the card catalogue, not the database.

### Owner — `ProfileController`, `[Authorize]`

| Endpoint | Notes |
|---|---|
| `GET /api/profile/me` | `MyProfileDto` = the public projection + email + `privateStats`. |
| `PUT /api/profile/me` | `UpdateProfileRequest`. Blank or omitted fields **clear** the value. |
| `GET /api/profile/me/avatar/limits` | `AvatarLimitsDto`, so the client can shrink before it uploads. |
| `PUT /api/profile/me/avatar` | multipart, field name **`file`** (binds to `IFormFile file`). |
| `DELETE /api/profile/me/avatar` | Falls the profile back to initials. |

A pinned commander must be a card of the local catalogue, and is stored in its standard form
(lower-case, hyphenated). Anything else is **rejected** (400, `That commander could not be
found.`), not stored: the profile projection skips oracle ids it cannot resolve, so saving it
unchecked would "succeed" and then render nothing. While the catalogue loads, a new commander
is a 503 (`Card data is still loading. Try again in a minute.`). A save that keeps or clears
the stored commander does not need the catalogue.

## Avatars

`Services/AvatarImage.cs` decides whether an upload is storable. **The declared
`Content-Type` and the filename are never consulted** — the format is read out of the
bytes, and the sniffed type is what gets stored and later served. The reading itself is
`Services/ImageSniffer.cs`, shared with the card scanner's frame check (`CardScanImage`);
the caps below are the avatar's own.

- JPEG, PNG and WebP (lossy, lossless and extended). Everything else is refused.
- ≤ `MaxBytes` (512 KB), ≤ `MaxDimension` (1024px), ≥ `MinDimension` (16px).
- The dimension cap is not redundant with the byte cap: a decompression bomb is small on
  the wire and enormous once decoded.

It does **not** decode pixels, so it is not a re-encode and will not strip a payload
appended past the image data. Three things carry that weight instead:

1. The format and its dimensions must genuinely parse — a renamed `.exe` fails here.
2. `GET .../avatar` pins the sniffed content type and sends `X-Content-Type-Options:
   nosniff` with `Content-Disposition: inline`, so no browser reinterprets a stored blob
   as script or markup.
3. The size cap keeps anything smuggled small.

If a decode ever becomes worth its dependency, re-encode inside `AvatarImage.TryValidate`
and no caller changes.

**Caching.** The avatar URL carries `?v={ticks}` from `AvatarUpdatedAt`, so a replaced
avatar is a new URL and the response can be `immutable` for a year. Conditional GETs are
answered from a strong ETag over the stored bytes.

The **client shrinks before uploading** (`utils/avatar-image.ts`): a camera-roll photo is
several megabytes and thousands of pixels wide, so without it the feature would fail for
most real photos on a phone. That is a usability measure, never a security one — the
server re-sniffs whatever arrives, because anything a browser can send, something else can
send too.

## Derived stats

Computed per request in `ProfileService.BuildProfileAsync`. Points worth knowing:

- **Card counts exclude decks.** Decks and collections share the `Collections` table;
  `IsDeck` separates "decks I built" from "cards I own", and copies sum
  `Quantity + QuantityFoil + QuantityEtched`.
- **Card counts and value exclude wishlists (#119).** A wishlist (`Collection.Kind ==
  "wishlist"`) holds cards the user wants, not owns. `Collections`, `CardsOwned` and
  `DistinctCards` leave wishlists out, and so does the owner's `CollectionValueUsd` /
  `CopiesValued`: a wanted card is never priced as if owned. Trade binders (`"trade"`) are
  owned and count. This matches the public collection summary. Tests:
  `ProfileServiceTests.A_wishlist_is_not_a_collection_the_user_owns`,
  `Wanted_cards_are_not_distinct_cards_owned`, `Wanted_cards_are_never_priced_into_the_collection_value`.
- **`CommentsReceived` excludes the author's own replies**, or anyone could inflate it by
  talking to themselves.
- **Recently active and published decks** use the same board counts (#843). `cardCount`
  covers the main board, including seeded commander rows. `sideboardCount` and
  `maybeboardCount` report the other boards separately. Each count includes all finishes.
- **Most-played cards** count a deck once per card with at least one main-board copy
  across all finishes and printings. Only `side` and `maybe` rows are off the main board.
  Basic lands are dropped. Without that the answer is Forest, Island,
  Mountain, Plains, Swamp for every player alive. "Is a basic land" is a property of the
  card definition, not the row, so the query over-fetches and filters after resolving.
- **Colour spread** counts a Commander or Brawl deck once per colour in the combined
  identity of its resolved commanders. Partners sharing green contribute one green deck.
  Decks without a resolved commander contribute nothing. `TopCommanders` and the deck
  count on `FavoriteCommander` still use the primary commander only.
- **`JoinedAt` is `User.CreatedAt`.** The previous implementation derived the entire
  profile from `ForumPosts`, so a member who had never published 404'd on their own page
  and a join date meant "first post".
- **Collection value** (owner only) prices foils at the foil price and counts
  `CopiesValued` separately, so a total is never mistaken for complete when a printing has
  no listing. It stops at `MaxRowsValued` (20,000) rather than scanning without bound.
- **"Edited" is not `UpdatedAt > CreatedAt`.** `ForumComment` initialises both from
  separate `DateTime.UtcNow` reads, so brand-new comments differ by ticks and were being
  labelled edited at random. `WasEdited` allows a one-second threshold.

## Client

| File | Role |
|---|---|
| `models/profile.models.ts` | Mirrors the DTOs. The C# side is the definition. |
| `services/profile-api.service.ts` | Both halves — `/api/users` and `/api/profile`. |
| `components/user-avatar/` | **The** avatar: picture, or initial on a hashed colour. players-list and user-profile each had their own before this, so one person was a different shape and colour depending on the page. New callers belong here, not in a third copy. |
| `community/user-profile/` | The public page, at `/u/:username`. |
| `profile/profile-edit/` | The account page, at `/account`, auth-guarded. |
| `utils/avatar-image.ts` | Client-side downscale + JPEG re-encode. |

`/account` is what the navbar's "Profile" item had always linked to; until this shipped
there was no route behind it and the item did nothing.

Capture harness: `shoot.js` routes `profile` and `account` (both ride the `auth: true`
credentials — the public profile needs a real username to point at, not a login), and
`shoot-states.js` states `players-grid`, `profile-decks` and `profile-comments`.
`user-avatar` is in `e2e/ui-coverage-allow.json` with its reason: it has no layout of its
own and is captured inside the three surfaces that do.

### Published decks follow the same rule

A published deck's forum page (`GET /api/forum/{postId}`) is as public as a profile, so it
obeys the same line: its cards are `PublicDeckCardDto` — card, printing, copies per finish,
board — and carry none of the owner's notes, tags, condition, language, acquisition date or
price at add. Posts and comments name their author by username; no public forum or profile
response carries a user GUID. See "Public deck rows" in `CARD_COLLECTION_FEATURE.md`; the
type-level guard is `PublicDtoPrivacyTests`.

## Reporting, hiding and blocking (MtgEngine#139)

A member can report a post, a comment or a profile, hide a post or comment from their own
view, and block another member. A moderator works the reports. Code: `ContentSafetyService`
and `SafetyController` (member tools), `ModerationService` and `ModerationController`
(queue), `ContentVisibility` (the per-viewer query filter), `Security/ModeratorPolicy.cs`
(options and policy). Migration `ForumSafety`. Tests: `ContentSafetyTests`,
`ModerationEndpointTests`.

### The privacy line

**No response names a reporter or a blocker**, though a blocked member can infer a block: the moderation queue shows counts, reasons and notes, never who filed them. A blocked
member can still read the deck. Their older comments disappear from its discussion, and
posting or editing a comment there returns 409 "You can't comment on this deck."

### Member endpoints — `SafetyController`, `[Authorize]`, `api/safety`

Every write is under `forum-write` (README "Rate limits"). Ids are the account id exactly as
the token's NameIdentifier carries it (the same string as `ForumPost.AuthorId`).

| Endpoint | Behaviour |
|---|---|
| `POST /api/safety/reports` | `ReportContentRequest { kind, targetId, reason, note? }` → 204. `targetId` is the post or comment id, or the **username** for a profile (stored as that user's id). 404 when the target does not exist or the reporter cannot see it; 400 "You can't report your own content."; 409 "You've reached today's report limit." past `Moderation:MaxReportsPerDay` (default 20) in the last 24 hours. A repeat report of the same target is a 204 that changes nothing (the first reason stands, a unique-index race counts as already reported). Reporting a post or comment also hides it for the reporter in the same save. Note trimmed, blank stored as null. An enum value outside the enum is a 400. |
| `GET /api/safety/blocks` | `BlockedUserDto[] { username, blockedAt }`, newest first, at most 200, live accounts only; deleted ones are dropped before the 200, so they take no place in it. |
| `PUT /api/safety/blocks/{username}` | 204, idempotent. 404 unknown member, 400 "You can't block yourself." |
| `DELETE /api/safety/blocks/{username}` | 204 always, also for no block or an unknown member. |
| `GET /api/safety/hidden` | `HiddenContentDto[] { kind, id, postId, authorUsername, excerpt, hiddenAt }`, newest first, at most 200, only targets that still exist, are visible and are someone else's; the others are dropped before the 200, so they take no place in it. Excerpt: the deck name for a post, the comment text for a comment, cut to 140 characters. |
| `PUT /api/safety/hidden/{kind}/{id}` | 204, idempotent. `kind` is `Post` or `Comment` (a profile is a 400); 404 when the target does not exist, or exists but is deleted, hidden by a moderator or (a comment) withheld by the deck author, the caller's own content included; 400 "You can't hide your own post." or "You can't hide your own comment." for the caller's own content that is still in view (MtgEngine#990). |
| `DELETE /api/safety/hidden/{kind}/{id}` | 204, idempotent. |

### What hides and blocks do to the reads

Filtered in the queries, before paging, so a page stays full. `GET /api/forum` and
`GET /api/forum/{postId}` stay `[AllowAnonymous]` and read the optional signed-in viewer:

- The list leaves out posts the viewer hid and posts by members the viewer blocked.
- A post page is a 404 when the viewer hid the post or blocked its author; its comments leave
  out comments the viewer hid and comments by members the viewer blocked.
- Commenting on a deck whose author blocked you is a 409.
- Anonymous readers also observe the deck author's blocks on comments.
- A hide never applies to the viewer's own post or comment. Rows stored before own hides were
  refused (MtgEngine#990) change nothing, and `DELETE` still removes them.

### Comments on the blocker's decks (MtgEngine#290)

When Alice blocks Bob, Bob's comments on every deck Alice published disappear from the
discussion for everyone, including Bob. Other people's comments stay in place. Comments
are flat, so there is no parent thread to remove. Bob's comments on other decks remain
public and Alice's personal block still hides them from her. Unblocking restores the same
rows, subject to any other hides or blocks. A block never deletes or edits a comment.

- `ContentVisibility.AllowedByDeckAuthor` checks the post author and commenter against
  the same block row in SQL. It applies before paging and counting. Forum detail, feed
  and publish summaries, published and top deck rails, comments received, and public
  directory counts and ranking all exclude those comments. Forum and user JSON reads
  send `Cache-Control: no-store` so the next request sees a block or unblock.
- Bob still sees those comments in his own profile, including `/api/profile/me`, and
  paged history. Personal hides, parent visibility and moderation still apply. Everyone
  else's view of Bob's recent comments, history, totals and comments posted excludes
  them. Following a history link opens the deck without the withheld comment.
- Reporting or hiding a withheld comment by ID returns the usual 404. Its excerpt
  disappears from personal hidden lists. Existing personal hides survive unblocking.
  Bob can still delete his own comment. Moderators use the same public views as other
  readers but can review and resolve existing reports in the moderation queue. A block
  leaves the moderator's `HiddenAt` and the queue's `isHidden` unchanged.
- While the block stands nobody can file a new report about such a comment, the deck's
  owner included. Report it before blocking, unblock first, or report the profile.

HTTP tests over SQLite live in `ViewerVisibilityEndpointTests` and `ModerationEndpointTests`.

### Visibility beyond the forum (MtgEngine#279)

Send the bearer token on public reads to apply the viewer's choices. Anonymous requests
see the public rows described above. A personal hide affects only the viewer who set it. A block
works in one direction, so the blocked member can still read the blocker's content.

- `GET /api/commanders/{oracleId}/decks` applies `ContentVisibility` before `limit`.
  It returns an array with no separate total. Commander popularity, rank, `deckCount`,
  history, card inclusion and similar-commander statistics remain community-wide.
- `GET /api/users/{username}` still returns the profile. The boolean `blockedByViewer` is
  true only when this viewer blocked the profile owner. In that case `publishedDecks`,
  `topDecks`, `recentlyActive` and `recentComments` are empty. The comments endpoint
  returns `items: []` and `total: 0`. Unblocking restores content subject to any
  remaining hides and the owner's deck privacy setting.
- The public deck rails use visible posts before ranking or taking six. `deckCount` and
  `stats.decksPublished` count all visible published decks. Each post's `commentCount`
  counts visible replies, and `stats.commentsReceived` excludes the owner's own replies
  on those posts. `stats.decksBuilt` and the format, colour and card statistics describe
  the library and keep their existing privacy rules.
- History includes a comment only when both it and the post it links to are visible.
  The first ten `recentComments`, `commentCount`, `stats.commentsPosted` and the pages
  and `total` at `GET /api/users/{username}/comments` use that same query. The owner
  projection at `/api/profile/me` also respects the owner's choices for forum content.
  Private deck and collection reads are unchanged.
- The player directory (`GET /api/users`) still lists accounts with public activity counts;
  `GET /api/players` leaves out the members the viewer blocked. Explore uses
  external card and EDHREC data. Safety lists and moderator tools retain their own
  access rules so members can undo a hide or block and moderators can review reports.

SQLite endpoint coverage lives in `ViewerVisibilityEndpointTests`.

### Moderators — `ModerationController`, policy `Moderator`, `api/moderation`

Moderators are configured, with no UI yet: `Moderation:ModeratorUserIds` lists account ids
(`Moderation__ModeratorUserIds__0=<id>`). The default is empty, so nobody is a moderator. The
policy is a signed-in account whose NameIdentifier is in that list (case-insensitive); anyone
else signed in gets 403, anonymous gets 401.

| Endpoint | Behaviour |
|---|---|
| `GET /api/moderation/reports?offset=0&limit=50` | `ReportedContentDto[]`: open reports grouped by target, most reported first, then most recently reported. `limit` 1–100, `offset` 0–1,000,000. Each entry: kind, targetId, postId, authorUsername, excerpt, content (a comment's whole text, null for the other kinds, because a block can take the comment off the deck page), isHidden, reportCount, reasons (count per reason), the newest 10 notes, first and last report time. Targets that are gone (deleted, deck deleted, account deleted) are skipped; moderator-hidden ones stay with `isHidden: true`. A profile reads its username as author and excerpt. |
| `POST /api/moderation/actions` | `ModerationActionRequest { kind, targetId, action, note? }` → 204, in one transaction. `Hide` sets `HiddenAt` on a post or comment, `Restore` clears it, `Dismiss` changes no content. Hide and Dismiss resolve every open report on the target. A profile can only be dismissed (400 "Profiles can't be hidden."). 404 when the target does not exist. An action that changes nothing (hide a hidden target, restore a visible one, dismiss with no open reports) writes no log row. |
| `GET /api/moderation/actions?offset=0&limit=50` | `ModerationActionDto[]`, the audit log, newest first. |

A moderator-hidden post or comment drops out of **every** public read through the global
query filters, the same way a deleted deck's discussion does (`CARD_COLLECTION_FEATURE.md`
"Delete is undoable"): forum list and post page, profiles, comment history, counts and
commander pages. A hidden post takes its comments with it. Republishing a hidden post updates
it and keeps it hidden.

### Account deletion

Deleting an account removes, in its transaction: reports it filed, reports about its profile,
posts and comments (and comments on its decks); hides it made and hides of its posts and
comments; blocks in both directions. The moderation log stays.

## Boundary with the collection domain

Profiles **read** collection data and never write it; nothing here changes the shapes in
`CARD_COLLECTION_FEATURE.md`. Adding a stat that needs new collection surface means
updating that document too.

## Compleat account management port (2026-10-20)

Existing users and PBKDF2 password hashes are preserved. Auth login/register still return token and username. New sessions use 15-minute access tokens (a Development run may lengthen them with the env var `Jwt__AccessTokenMinutes`, clamped to 1..480, for long capture runs; every other environment ignores it, and sign-out or a credential change still revokes a long token on its next request) and 30-day rotating HttpOnly, Secure, SameSite=Strict refresh cookies. Refresh replay revokes its device family. The API checks account version and session revocation on each authenticated request, including life-counter seat attribution. An access token without a session claim, as minted before this, is refused; sign in again.

Account routes under /api/account provide email verification/resend, password/email changes, device listing/revocation, sign-out-everywhere and password-confirmed deletion. Recovery is /api/auth/password/forgot and /password/reset. Six-digit codes expire after 10 minutes, allow five attempts and are rate-limited; unknown recovery addresses get the same response. Email SMTP configuration is Email:Smtp:Host/Port/User/Password/UseStartTls/TimeoutSeconds and Email:From. A TimeoutSeconds outside 1 to 60 or an Email:From that is no address stops startup. Development without SMTP logs messages; production requires delivery configuration.

### Sharing a browser across accounts (#1209)

Tabs share one `compleat_refresh` cookie at `Path=/api/auth`. The last login or registration
sets it. Each tab can still have an access token for a different account.

- `POST /api/auth/refresh` accepts an optional `expectedAccountId` (the GUID from
  `GET /api/account`) alongside `rememberMe`. Omit it to refresh the cookie's account.
  A malformed ID returns 400. An unexpired cookie of another account returns 409 with
  `Detail` “Another account is signed in in this browser.” Both leave the cookie and
  session unchanged. The account is compared before the replay check, so a tab that
  sends a cookie another account has just renewed does not end that sign-in. It gets
  409 for a revoked cookie of another account too. An invalid, expired or revoked
  cookie otherwise returns 401. Replaying a spent cookie without an ID, or with its
  owner's ID, still revokes the family.
- A refused refresh never deletes the cookie. Its answer can arrive after another
  account has signed in, and would delete that account's new cookie.
- `POST /api/auth/logout` returns 204. It ends the bearer token's session.
  If the cookie belongs to the same account, logout also ends its session and clears it.
  Only logout accepts an expired, otherwise valid access token to identify the sign-in.
  Without a readable token (including a bad signature), the cookie determines which
  session to end.
- `POST /api/auth/password/reset` revokes the reset account's sessions and clears the
  cookie only if it belongs to that account.
- The browser omits this cookie on `/api/account`. Changing a username, password or
  email and signing out everywhere revoke all of the caller's sessions. Deletion removes
  them. These actions leave the browser cookie alone. A revoked cookie fails on the next
  refresh. Submitting the current username unchanged keeps the session.

### Email verification (SHELL-04, #108)

Registration sends a verification code. `POST /api/account/verify-email/resend` answers
`EmailVerificationResend { sent, retryAfterSeconds }`: `sent` is false inside the one-minute
per-account cooldown (and for an already verified account), and `retryAfterSeconds` says when
the next request would send. The caller is always the signed-in owner, so the answer reveals
nothing about any other address; anonymous recovery keeps its identical response for every
address. A new code marks every earlier unused one spent. `GET /api/account` carries
`emailVerified`, read from `User.EmailVerifiedAt` on the server; the client never asserts it.
`MyProfileDto` deliberately does not repeat it: one account read is the single source.

A code counts as sent only when its mail went out (#1264). It is stored after the mail server
accepted the mail, so a failed send starts no cooldown and leaves an older code valid; the next
press tries at once. Requests for one account and purpose take turns. The send does not stop when
the browser goes away. `Email:Smtp:TimeoutSeconds` (1 to 60, 10 by default) limits it from
connecting to the mail server's last answer. A request that waits three seconds for its turn gives up
as a failed send. If the address changed meanwhile, the code is dropped. A mail that the server
delivers after the limit still counts as failed: its code does not work, and only the limit of ten
requests a minute per IP address holds back the next press.

A failed resend answers 502, "We could not send the email. Please try again." Registration and an
email change succeed when their mail fails, and recovery keeps its identical 204. The log names the
kind of error, never the address, the code or the mail server's own words. Missing mail settings are
not a failed mail: registration and an email change then answer 503 after they took effect, and
recovery answers 503 for known addresses only (#1234).

Publishing or republishing a deck and adding or editing a forum comment require a verified
email address, including for moderators (#32). Anyone can still read the forum. Signed-in
authors can still delete their own posts and comments without verifying. The server checks
`User.EmailVerifiedAt` on each write that needs verification. Verifying works immediately
with the same token. Changing the address requires verifying the new one.

After authentication, rate limiting and input validation, an unverified caller gets 403
before the server looks up the deck, post or comment. The ProblemDetails title is
“Email not verified” and the detail is “Verify your email before you post. You can do it in
Account & security.” Clients identify this response by `emailVerificationRequired: true`.

The client keeps that status in `EmailVerificationService`, loaded whenever a session exists.
Three places read it: the shell's `app-email-verification-banner` (signed in, unverified,
not on `/account/security`, until dismissed for the session), the Settings "Account &
security" card, and `app-email-verification`, the verify/resend form that leads
`/account/security`. The form counts the server's `retryAfterSeconds` down on the resend
button and shows its feedback inside the form, next to the control that caused it.

Deletion removes collections, storage locations (including empty ones), decks, forum contributions and avatar bytes, and anonymizes the account. Shared game-history records can remain. Private money fields never enter public account/profile responses. The browser exposes Account & security from the profile and account menus, plus recovery from sign-in.

## Username changes and profile deck privacy

GET /api/account/username-available?username=... checks availability for the authenticated owner. PUT /api/account/username takes username and currentPassword. Names use the existing 3–32 ASCII letters/digits/underscore vocabulary, with reserved system names excluded and case-insensitive conflict checks. Changes have a 30-day cooldown. User IDs and owned data remain stable; forum post/comment author names update in the same transaction. A rename revokes all sessions. The next refresh with an old cookie is refused. Old profile URLs stop resolving. New login tokens carry the new name.

GET/PUT /api/account/deck-privacy reads/writes {hideProfileDecks:boolean}. When true, public profiles omit published/recent/top deck rails, commander and most-played-card rails, deck counts, format/color statistics and deck activity timestamps. The player directory omits the deck count too. Owner projections still include their data. Already-published forum posts remain public until separately unpublished; this setting controls profile discovery, not forum publication. Public profile/directory responses use no-store.

Migration ProfileParity adds HideProfileDecks (false for existing rows, preserving previous visibility) and nullable UsernameChangedAt. Controls are on Account & security and reuse the shared account panel styles.

## Audit hardening (2026-10-25)

Registration and rename share the reserved-name policy. Username and email uniqueness
is case-insensitive in the database, including writes that race the service precheck.
The migration refuses existing case-only duplicates instead of silently combining accounts;
those conflicts must be resolved against the actual account owners before upgrading.
Expired account sessions and verification/reset codes are pruned daily. Revoked refresh
hashes remain until their original expiry so replay detection continues to revoke a family.
The player directory ranks and limits in SQL before materializing results.

Public forum lists accept offset/limit (default 50, maximum 200); post detail accepts
commentOffset/commentLimit with the same defaults and maximum. Responses retain their
existing array shapes. Historical merge-migration correction protects databases that have
not yet applied it; metadata already overwritten by the old migration cannot be recovered
without a pre-migration backup.
