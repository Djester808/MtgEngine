# Compleat

Formerly MTGEngine. This is the Compleat API; its browser client is in the sibling `mtg-client` repository. Project paths, namespaces and database settings retain their existing names for compatibility.

ASP.NET Core (.NET 10) API behind the MTG deck builder. The Angular client lives in the
sibling `mtg-client` repo.

The engineering standards for this repo are in [CLAUDE.md](CLAUDE.md); read it before
changing anything here.

## Game implementation status

All game execution code, state models, sessions, card execution projections, tests,
and the table prototype have been removed. Game implementation starts from an empty slate.
Collection, decks, accounts, forum, the reference rulebook, and the life counter remain.
Historical database migrations remain immutable; existing game tables are no longer
mapped by the app, and no saved database files are deleted. Research files are historical
reference evidence, not an implementation or an active rebuild specification.

## Solution structure

```
MtgEngine.sln
├── MtgEngine.Domain/          # Models, enums, value objects. The leaf: no ASP.NET, no EF Core.
│   ├── Enums/Enums.cs
│   ├── Models/                # Card, Collection, User, ForumPost, LifeMatch, price snapshots
│   └── ValueObjects/          # ManaCost, CardPrices
│
├── MtgEngine.Api/             # Controllers, services, EF DbContext, DTOs, mapping
│   ├── Controllers/           # Auth, Cards, Collections, Decks, Commanders, Forum,
│   │                          # Matches, Profile, Rules, Users, Vision, Preferences, Admin
│   ├── Services/              # Collection/deck domain, Scryfall + bulk data, price history,
│   │                          # AI deck building, commander analysis, comprehensive rules
│   ├── Knowledge/             # Live runtime assets: commander doctrine, comprehensive rules
│   ├── Data/                  # MtgEngineDbContext (SQLite)
│   └── Migrations/
│
└── tests/                    # API tests
```

## Features

- **Collection and decks** — per-printing entries with foil/non-foil quantities across
  boards, deck import, CSV collection import from ManaBox, Moxfield, Archidekt and TCGplayer,
  price tracking and history. `GET /api/decks/{deckId}/ownership` shows the owner where copies
  are stored and what the missing cards cost. See `CARD_COLLECTION_FEATURE.md`.
- **AI deck building** — build, refine and explain Commander decks against the doctrine in
  `MtgEngine.Api/Knowledge/commander-doctrine.md`, which is injected verbatim into prompts.
- **Commander tools** — stats, suggestions, synergy scoring, EDHREC-backed pools.
- **Comprehensive Rules knowledge base** — `/api/rules` parses the published rules text at
  startup into sections, rules, keywords and glossary.
- **Profiles and forum** — public profiles (`USER_PROFILE_FEATURE.md`) and deck discussion.
- **Life counter** — the table at `/tools/life-counter` and the matches it files
  (`LIFE_COUNTER_FEATURE.md`).

## Running

The API holds file locks on the SQLite database and its own dll, so stop it before you
build or test:

```bash
Stop-Process -Name MtgEngine.Api -Force
```

Build, test, and run:

```bash
dotnet build
```

```bash
dotnet test
```

```bash
dotnet run --project MtgEngine.Api
```

The API listens on `https://localhost:7001`; the dev client runs on `http://localhost:4200`.

`CARD_COLLECTION_QUICKSTART.md` walks through exercising the API by hand.

## Configuration

Every setting can come from `appsettings.json`, user secrets, an environment variable (`__` for
`:`) or the command line; the last of these wins. A blank value counts as not set, and a bad one
stops the start with one sentence that says what to change.

| Setting | Default | What it does |
|---|---|---|
| `ConnectionStrings__Default` | `mtgengine.db` in `Data__Directory`, or else in the folder the API is started from | The SQLite database, e.g. `Data Source=/data/mtgengine.db`. A plain path, not a `file:` URI; its folder must exist |
| `Data__Directory` | not set | One folder for everything the API keeps. A full path; created if missing |
| `BulkData__Directory` | `bulk-data` in `Data__Directory`, or else beside the app | Scryfall's card files |
| `ScryfallCache__Directory` | `card-cache` in `Data__Directory`, or else beside the app | Answers of the live card API |
| `PriceBackfill__Directory` | `price-history` in `Data__Directory`, or else beside the app | MTGJSON's price files |
| `Cors__AllowedOrigins__0`, `__1`, ... | `http://localhost:4200` in Development, nobody elsewhere | Browser origins that may call the API. Each exactly `scheme://host[:port]`, `http` only for this machine. Once set, only the list counts, in Development too |
| `ReverseProxy__KnownProxies__0`, `__1`, ... | none | Addresses of proxies whose `X-Forwarded-For` and `X-Forwarded-Proto` are believed |
| `ReverseProxy__KnownNetworks__0`, `__1`, ... | none | The same for whole networks, e.g. `10.0.0.0/24` |
| `ReverseProxy__ForwardLimit` | `1` | How many proxies a request passes, 1 to 10 |
| `AllowedHosts` | `*` (any) | The host names the API answers to, with `;` between them; any other gets a 400 |
| `--urls` or `ASPNETCORE_URLS` | `https://localhost:7001;http://localhost:5001` | The addresses to listen on. `ASPNETCORE_HTTP_PORTS`, `ASPNETCORE_HTTPS_PORTS` and `Kestrel__Endpoints__...` work too |

So a folder or database is the setting of its own first, then `Data__Directory`, then the default. The API logs
the four full paths at every start.

To move existing data, stop the API and move `mtgengine.db` together with its `-wal` and `-shm`
files and the three folders. Otherwise the API starts with a new, empty database, and logs the
warning `No database at <path>, a new empty one was created`. On a first start that is right.

To update, stop the API, pull, build and start, in that order. A running API reads
`appsettings.json` again when it changes, so a pull under it can close its ports; and a program that
was not built again may not accept the new settings.

`dotnet run` takes the ports from the launch profile, so name others after `--`:

```bash
dotnet run --project MtgEngine.Api -- --urls http://localhost:8080
```

### Behind a proxy

Name the proxy, or every visitor has its address and they all share one rate limit. For a client at
`https://app.example.com`, the API at `https://api.example.com` and one proxy at `10.0.0.5`:

```
AllowedHosts=api.example.com
Cors__AllowedOrigins__0=https://app.example.com
ReverseProxy__KnownProxies__0=10.0.0.5
```

The proxy itself must set both headers and drop what the client sent: `X-Forwarded-For` to the
address it got the request from, `X-Forwarded-Proto` to the scheme the client used. It must also pass
on the host name the client asked for, which `AllowedHosts` is compared with. In nginx:

```
proxy_set_header Host $host;
proxy_set_header X-Forwarded-For $remote_addr;
proxy_set_header X-Forwarded-Proto $scheme;
```

With two proxies in a row (`ReverseProxy__ForwardLimit=2`, both listed) only the outer one does this.
The inner one adds the outer one's address to `X-Forwarded-For` and passes `Host` and
`X-Forwarded-Proto` on.

List only proxies you run. Whoever is listed can claim any client address, and so a new rate limit
with every request. `ASPNETCORE_FORWARDEDHEADERS_ENABLED` believes every sender and stops the start.

Outside Development the API sends `Strict-Transport-Security: max-age=2592000` (30 days) over https,
never for `localhost`.

## Rate limits

Every request passes a global limiter, and each endpoint below also carries a named policy
(`MtgEngine.Api/RateLimiting/`). The limits are configuration: the `RateLimiting` section of
`appsettings.json`, overridable per environment (`RateLimiting__Import__PermitLimit=10`).
Past a limit the API answers **429** with `Retry-After` (seconds) and a ProblemDetails body
whose `detail` reads "Too many requests. Try again in N seconds."

| Policy | Partition | Default | Endpoints |
|---|---|---|---|
| global | client IP | 300 / min | every request |
| `auth` | client IP | 10 / min | `/api/auth/*` except seat sign-in; `/api/account/*` changes |
| `seat-auth` | client IP | 30 / min | `POST /api/auth/seat-token`, `/seat-token/revoke`, `POST /api/matches` |
| `public-read` | client IP | 120 / min | anonymous reads: `/api/explore/*`, `/api/commanders/*` (not suggestions), forum list and post, `/api/rules/*`, `/api/users/*`, public collection summary |
| `csp-report` | client IP | 60 / min | `POST /api/csp-reports` |
| `ai` | user | 20 burst, +10 / min | every action that can reach the Anthropic API, including the two AI apply routes |
| `candidate-browse` | user | `rank=synergy`: the `ai` limits, own bucket; other ranks: the `collection-query` limits | `GET /api/cards/candidates` |
| `import` | user | 5 / min | `POST /api/decks/import`, `POST /api/decks/import/file`, `POST /api/collections/{id}/import/preview`, `POST /api/collections/{id}/import` |
| `forum-write` | user | 10 / min | forum publish, delete, comment, edit, delete comment; `/api/safety` report, block, unblock, hide, unhide; `POST /api/moderation/actions` |
| `collection-query` | user | 60 burst, +30 / 10 s | `POST /api/collections/{id}/query`, `GET /api/collections/{id}/export` |

"Client IP" is the socket peer, or behind a proxy listed in `ReverseProxy` the address that proxy
names (see "Behind a proxy"); behind any other proxy every caller shares the proxy's address. A
"user" partition falls back to the client IP for a caller with no account.
`RateLimitCoverageTests` fails when an anonymous endpoint has no policy or an AI-backed one
is not under `ai` or `candidate-browse` (the policies that meter model calls).

## Health

Two addresses for whatever watches the server. Neither needs a sign-in nor counts towards a rate
limit, and neither calls another site.

- `GET /health/live` answers 200 `{"status":"healthy"}` while the server runs.
- `GET /health/ready` checks the database, the card data and the rules:

```json
{"status":"degraded","checks":{"database":{"status":"healthy"},"cards":{"status":"degraded","detail":"Card data is still loading.","lastRefreshedAt":null},"rules":{"status":"healthy"}}}
```

`healthy` and `degraded` are 200, `unhealthy` is 503. Degraded means the app works with less: the card
data is loading, incomplete or more than two days old. Read `status` to hear of it, and do not take
the server away for it. `lastRefreshedAt` is the last time (UTC) the card data was known to be current.

The answer of `/health/ready` is kept for five seconds, so any number of calls costs one run of the
checks. That is instead of a limit, whose 429 a monitor would read as an outage. A check is logged
when what it says changes, not at every call.

Plain http is redirected to https here like everywhere else, and a host name that `AllowedHosts` does
not list gets a 400.

## Security headers

Every API response carries `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
`Referrer-Policy: no-referrer`, `Permissions-Policy: camera=(), microphone=(), geolocation=()`
and `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'`: a response is data, so
it may load nothing and be framed by nobody (`MtgEngine.Api/Security/SecurityHeaders.cs`; Swagger UI
in Development is left without the policy, every other environment sends it everywhere). The client's page policy is a different one and is
documented in the mtg-client README, "Security headers". Its `report-uri`, `POST /api/csp-reports`,
is anonymous, has its own per-IP `csp-report` limit, refuses a body over 16 KB with a 413, and logs each
violation as a warning. `SecurityHeadersTests` covers both.
