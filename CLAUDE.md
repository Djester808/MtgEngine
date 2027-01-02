# MtgEngine.Api — engineering standards

## Agent skills

### Issue tracker

Track specs and tickets in `Djester808/MtgEngine` GitHub Issues. Read `docs/agents/issue-tracker.md` before tracker operations.

### Triage labels

Use the five default roles in `docs/agents/triage-labels.md` when triaging or publishing tickets.

### Domain docs

Use a single root glossary and ADR directory. Read `docs/agents/domain.md` before domain exploration or documentation.

ASP.NET Core (.NET 10) API for the MTG deck builder. Angular client lives in the
sibling `mtg-client` repo. These are the rules that keep new code from
re-introducing the debt we deliberately cleaned up. When a rule below and the
surrounding code disagree, the rule wins — fix the code, don't copy it.

## Verification — never report a UI fix you have not looked at

**A passing unit test is not evidence that the screen is fixed.** A green suite proves the
function you wrote does what you think; it says nothing about whether the component is
wired up, whether the branch you changed is the one that runs, or whether the user is
even on the page you edited. Every one of those has been the actual bug here.

Before telling the user a user-visible defect is fixed:

1. **Open the app and look at the thing.** Dev client is `http://localhost:4200`, API on
   `https://localhost:7001`. There is a Selenium harness in `mtg-client/e2e`. Drive it to
   the exact control — open the dropdown, scroll the list, click the toggle — and look.
2. **Reproduce the failure first.** If you cannot make it fail, you do not know what it
   is, and you must say so instead of shipping a plausible change.
3. **If you cannot verify, say the word "unverified" in the report**, and say what you'd
   need to verify it. Do not describe a speculative change as a fix.

Guessing repeatedly and reporting each guess as a fix wastes the user's money and their
time re-testing. Three separate rounds were burned that way on the collection grouping
picker. One screenshot of the open dropdown would have settled it on round one — ask for
the specific artifact you need, or go get it yourself.

Reason from the code to form a hypothesis. Confirm it against the running app before it
becomes a claim.

## Mobile/app is the baseline for anything that reaches a screen

The client is designed narrow-first and judged at 375 × 667 before any wider size, and it
is headed for a packaged build (PWA/Capacitor). That constraint travels with API work:
default page sizes small enough to render on a phone, payloads that do not assume a wide
table, and ProblemDetails `Detail` strings short enough to read inside a sheet.

The layout standard itself lives in **`mtg-client/CLAUDE.md` § "Mobile is the baseline"** —
read it before touching anything under `mtg-client/src/` (the docs hook enforces that
anyway). It is the source of truth for breakpoints, the shared style vocabularies, the
reflow-vs-pan rule, and the capture harness that any phone-layout claim has to come from.

## Build / run gotchas (read first)

- **Stop the API before building or testing.** `MtgEngine.Api` holds file locks
  (the SQLite db, the built dll); `dotnet build`/`test` fail with locked-file
  errors while it runs. `Stop-Process -Name MtgEngine.Api -Force` first.
- **Start the API for a check with `dotnet run --project MtgEngine.Api --launch-profile no-ai`.**
  A plain `dotnet run` uses the owner's key from user-secrets, and a page can call the model
  without a click (the scanner does). The profile sets `Anthropic__Enabled=false` and a dummy
  key: AI routes answer 503 and nothing is billed. Starting the dll directly reads no profile,
  so set both variables. Use the plain command only when the owner asked for live AI.
- API listens on `https://localhost:7001`. Dev client on `http://localhost:4200`.
- Tests are xUnit in `tests/MtgEngine.Api.Tests`. Run `dotnet test` from the
  solution root (after stopping the API).
- **`global.json` pins the SDK to 10.0.405 or later** (`rollForward: latestFeature`).
  10.0.405 ships runtime 10.0.16, the first outside CVE-2026-128145; the pin sits in
  the newest feature band because any lower pin (10.0.116 also ships 10.0.16) would
  let roll-forward accept a 2xx/3xx SDK with an unpatched runtime. An older SDK fails every
  `dotnet` command with "A compatible .NET SDK was not found" — install the current
  .NET 10 SDK, do not loosen the pin. Dependabot keeps the pin current.
- **NuGet versions live only in `Directory.Packages.props`** (central package
  management). Add a package with `<PackageVersion>` there and a version-less
  `<PackageReference>` in the project; a `Version` on the reference fails restore
  (NU1008).

## Knowledge docs — read the relevant one BEFORE you write code

This file is loaded automatically every session; the documents below are not. Open the
one that covers your area first, and treat it as authoritative over surrounding code.

**This is enforced, not requested.** `.claude/hooks/require-docs.js` runs as a
`PreToolUse` hook on `Edit`/`Write`/`MultiEdit`/`NotebookEdit` and **denies** the call
when the file is governed by a doc that has no `Read` for it in the current session's
transcript. The instruction below had been in this file for a while and was still being
skipped — an instruction the assistant is asked to follow is not a control, so the docs
got a gate like everything else here (build gate, arch tests, CI). The check reads the
transcript, so it cannot be satisfied by asserting you read something. Edit the rule
table in that script when a doc starts governing new files; if it fires, read the doc —
do not route around it by editing a different file.

**The client's standards are gated the same way.** `mtg-client/CLAUDE.md` is *not*
auto-loaded when you work from this repo — only this file is — so anything under
`mtg-client/src/` requires reading it first. That gap is not hypothetical: a session
wrote ~200 lines of client code without it and duplicated `card-search-base.ts`'s entire
filter vocabulary, which that doc explicitly forbids. Reading this file does not satisfy
that rule; the hook matches on the trailing path, so the two CLAUDE.md files are
distinct.

- **`MtgEngine.Api/Knowledge/commander-doctrine.md`** — the deck-building standard every
  AI pass reasons from (suggestions, synergy scoring, reason writing, deck building).
  **It is a live runtime asset**: `CommanderDoctrine.cs` loads it and it is injected
  verbatim into prompts, so editing it changes the app's judgement with no C# change.
  Read it before touching `AiBuildService`, `SynergyService`, `DeckSuggestionsService`,
  `CandidateRanking`, or any prompt text. Never duplicate it into another repo — a
  second copy silently drifts and the two halves start disagreeing.
- **`MtgEngine.Api/Knowledge/comprehensive-rules.txt`** — the Magic Comprehensive Rules
  exactly as Wizards publishes them, and **a live runtime asset**: `ComprehensiveRules.cs`
  parses it at startup into the sections, rules, keywords and glossary that `/api/rules`
  and the `/kb` page serve. **Do not hand-edit it.** Moving to a new rules release is a
  file swap: download the current text from Magic.Wizards.com/Rules and replace the file.
  The parser throws on any line it does not recognise, so a format change fails at
  startup rather than serving a partial rulebook — if that happens, fix
  `ComprehensiveRulesParser`, never the document. Nothing about this knowledge base
  describes an implementation: it had entries badged "implemented"/"partial"/"stub" and
  mechanics documenting C# types back when it was a window onto a rules engine, and that
  engine is gone. Keep it a reference to the game's rules.
- **`CARD_COLLECTION_FEATURE.md`** — collection/deck domain: models, endpoints, price
  tracking. Read before changing `CollectionService`, `CollectionCard`, or the
  collection/price endpoints, and **update it in the same commit** when you add surface.
- **`USER_PROFILE_FEATURE.md`** — accounts and profiles: the public/private line, the
  avatar upload gate, and how each derived stat is computed. Read before changing
  `ProfileService`, `ProfileController`, `UsersController` or `AvatarImage`. The rule it
  exists to protect: **counts are public, money is not** — a public profile never carries
  what a collection is worth, and the DTO has nowhere to put it.
- **`LIFE_COUNTER_FEATURE.md`** — the life counter at `/tools/life-counter` and the games it
  files: which numbers a table has to keep and the rule behind each, and the attribution rule
  the whole feature turns on — **a seat counts towards an account only when that account
  signed in at that seat**, proved by that player's own token and never by a user id in the
  request. Read before changing `LifeMatchService`, `MatchesController`, `TokenService`, or
  the client's `tools/life-counter` components.
- **`CARD_COLLECTION_QUICKSTART.md`** — how to exercise the API by hand.

⚠️ The two `CARD_COLLECTION_*` docs predate later work and have drifted: they still
describe a boolean `IsFoil` (now `Quantity`/`QuantityFoil`), a unique index on
`(CollectionId, OracleId)` (now `(CollectionId, ScryfallId, Board)`), a hardcoded
`DefaultUserId` (auth now deny-by-default JWT), and port 5000 (now `https://localhost:7001`).
Trust the code for those specifics; fix the doc when you touch the area.

## Layering

- `MtgEngine.Domain` — models, enums, value objects, interfaces. **No ASP.NET,
  no EF Core, no dependency on `MtgEngine.Api`.** It is the leaf.
- `MtgEngine.Api` — controllers, services, EF `AppDbContext`, DTOs, mapping.
- **Controllers stay thin:** validate/bind, call one service, return the result.
  No business logic in controllers, and no `catch`: a failure is a typed exception
  the handler maps. No controller touches the `DbContext`; the arch tests keep
  the Controllers and Mapping layers clean of it. A claim the action needs is read
  with `User.RequiredClaim(...)`, which is a 401 when the token lacks it.
- Services return DTOs, never tracked entities, to callers/controllers.

## Errors — never a bare 500, never echo internals

- Services throw **typed domain exceptions**; `AiExceptionHandler`
  (`Services/AiExceptionHandler.cs`) maps them to ProblemDetails (RFC 7807) in
  one place. Do not add per-endpoint try/catch that formats errors — extend the
  handler instead.
  - `ResourceNotFoundException` → 404
  - `InvalidResourceStateException` → 409
  - `InvalidRequestException` → 400 · `ContentTooLargeException` → 413 (the
    same 413 Kestrel gives past a `[RequestSizeLimit]`)
  - other bad requests are left to the framework; where a form is read in a filter
    (`[ReadFormFirst]`), the filter answers a stalled upload (408), a short body (400) and
    malformed multipart (400) itself, each with a fixed `Detail`
  - `AiUpstreamException` → 502 · `TaskCanceledException`/`TimeoutException` → 504
  - `ConfigurationException` → 503
  - anything else → framework 500 (a bug — add a mapping or fix the throw site)
- **Never return an exception's raw `Message` to the client** when it can contain
  request content, upstream response bodies, API keys, or config paths. Log the
  detail; return a fixed, safe `Detail` string (see the AiUpstream/Configuration
  arms for the pattern).

## Request validation

- Every request DTO validates its inputs with **DataAnnotations**
  (`[Required]`, `[StringLength]`, `[Range]`, `[MaxLength]`). MVC runs these
  before the service does; EF `HasMaxLength` does **not** protect the service.
- On **positional records**, attributes target the constructor parameter
  directly — `[Range(0, 9999)] int Quantity`, **not** `[property: Range(...)]`.
  The `property:` form throws at model-bind time (500 on every call).
- Keep DTO caps aligned with their sibling requests (e.g. add and update of the
  same field share the same `[Range]`/`[StringLength]`).

## User-input safety

- **Regex built from user input goes through `RegexSearch`** (`Services/RegexSearch.cs`).
  It gives each name 50 ms and the whole search 2 seconds. A name that times out is
  tried once more, then the search is refused. Never treat a timeout as no-match:
  that drops a card without saying so (#1131). A slow or invalid pattern is refused
  with a reason: card search answers 400 (`CompileForCardSearch`), the collection
  page returns no rows with `QueryError`. Never run an un-timed regex over a user
  pattern (ReDoS).
- **Cache keys must exclude attacker-controlled free text.** Key on stable ids
  (oracleId), then re-derive the trusted fields from your own store — do not
  trust a caller-supplied name/text as part of a cache key or a prompt (prompt
  injection). See `DeckSuggestionsService`.
- Cap page/window sizes server-side (`CandidateRanking` clamps to
  `MaxScoreWindow`); never let a caller request an unbounded scan.

## Cancellation & long work

- Thread `CancellationToken` through AI calls, DB queries, and any loop that can
  run long; call `ct.ThrowIfCancellationRequested()` before each expensive stage.
- Per-resource critical sections use a keyed `SemaphoreSlim` from a `static
  ConcurrentDictionary` (see `AiBuildService` deck locks) — not a single global
  lock.
- Bulk mutations use `ExecuteUpdateAsync`/`ExecuteDeleteAsync`, and delete
  dependent rows (forum posts/comments on deck delete) so nothing is orphaned.

## Caching & correctness

- Versioned caches carry a `ModelVersion`/`CacheVersion` in the lookup key, so a
  bumped version invalidates stale rows instead of serving them.
- Model ids come from `Anthropic:Models` (`AnthropicModels`, one property per AI role,
  validated at start) — never a literal in code. An AI cache version is built by
  `ModelCacheVersion` from a hash of every role id that shapes the answer plus a prompt
  suffix, so moving any of those roles turns the cache over by itself. No request sends
  `temperature`: Opus 5.5 rejects the sampling parameters and Sonnet/Haiku 5.5 accept only
  the default, so none is sent.
- Distinguish "empty but cacheable" (upstream 404) from "transient failure"
  (`EnsureSuccessStatusCode` → throw, return uncached) — don't cache a transient
  error as an empty result. See `EdhrecPoolService`.
- Count across **all** relevant rows/boards, not just `main` (e.g. card totals
  sum `Quantity + QuantityFoil` across boards).
- Background maintenance goes in a `BackgroundService` registered in
  `Program.cs` (see `CacheCleanupWorker`), using `IServiceScopeFactory` for
  scoped services.

## Tests must earn their place

A test exists to catch a regression. One that cannot fail, or fails for the wrong reason, is worse than none: it
reports green while the behaviour is broken. A deep review found two of those in a merged PR here (they passed on
the base because deny-by-default returned the same 401).

- **Test real behaviour.** Call the real function, endpoint, service or component through its public surface and
  assert on what a caller or user sees. Fake only the boundary you do not own (network, clock, AI, file system).
  Asserting that a mock returned what it was told, restating the implementation, or only checking that something
  "was called" or "is truthy" does not count.
- **Prove it can fail.** Show every new test red against the base or with the fix reverted, and put the red output
  in the PR. When a test could pass for another reason, assert the specific reason (the ProblemDetails `Detail`,
  the row that must not exist).
- **Mutation-resistant.** Changing the code under test must break a test: a flipped condition, a moved boundary,
  a dropped statement, a swapped return value. Run `dotnet tool restore`
  from the solution root to use the pinned Stryker.NET version.
  - **Let the gate write the config.** `node tools/mutation/gate.js --plan --base origin/master` prints the
    character-offset spans and writes one config per project. The local `test-case-filter`
    selects test classes in files that name a changed type (`--filter "<expr>"` to override). Run the
    printed commands from the solution root, then `node tools/mutation/gate.js --score`. If it prints
    survivor commands, you can run those locally and score again. They select the exact surviving
    and uncovered spans, drop the test filter and turn coverage analysis off so every test can
    kill them. The local plan's class filter can miss kills that CI finds.
  - Scope it to the changed lines with a span: `dotnet stryker -m "**/File.cs{start..end}"`. A plain
    `-m "**/File.cs"` mutates the whole file. `start` and `end` are character offsets into the file, not line
    numbers (drop the BOM, count each CRLF as two characters). Before a full run, check that the mutants in
    the span do not all report "Removed by mutate filter"; if they do, the offsets are wrong.
  - Do not scope with `--since`. A changed test file marks every mutant its tests cover as changed, so a PR
    that adds tests widens `--since` far past the change.
  - To run only the relevant tests, put `"test-case-filter"` in a `stryker-config.json` under
    `"stryker-config"`. The pinned `dotnet-stryker` (5.2.0) has no `--test-case-filter` command-line flag.
  Report the mutation score of the changed code; kill every surviving mutant with an assertion or explain it.
  - **CI measures it on every pull request.** The `mutation` workflow measures added or edited lines in
    `MtgEngine.Api` and `MtgEngine.Domain`, excluding migrations, designer files and build outputs.
    Above `MUTATION_MAX_LINES` (400) it suggests splitting the PR and still measures the change.
    Each of up to three parallel Windows jobs starts Stryker once for one project. The 253-line
    trial gave each job 65–79 mutants, so aim for 85 lines per job. Add jobs above 85 and 170
    lines. If both projects change, reserve one job each and split the larger above 85 lines.
    Build, initial tests, mutant compilation and coverage took 15.0–15.4 minutes per start in
    the trial, leaving about 20 of the 35 minutes (`MUTATION_TIMEOUT_MIN`) for mutant tests.
    The workflow allows 40 minutes per shard including setup and upload.
    CI runs only the tests Stryker identifies as covering each mutant. A missed association can
    leave a false survivor or a false `NoCoverage`. For a full-suite check, extract the
    `mutation-report` artifact into `.mutation-gate` at the same revision with Windows line endings
    and run the survivor command from the merge log. This manual check does not change CI's verdict.
    Each shard must report every planned file, even those with no mutants. The merge scores
    completed reports together. A kill or mutant timeout counts as detected. If Stryker filters
    a mutant that starts on a changed line and extends beyond the hunk, the summary lists its
    span and counts it as known but not run. It stays out of the score.
    The advisory check fails below `MUTATION_THRESHOLD` (80%), on a failed or incomplete run,
    or when known mutants exist but none can be scored. No changed source
    or a complete run with no mutants passes, subject to the comment checks below. The PR summary
    lists unmeasured spans and fits whole rows within 60,000 characters. The `mutation-report`
    artifact contains every row in `full.md`. For the full run locally use
    `node tools/mutation/gate.js --base origin/master` (all tests, shards run serially).
  - **Explain a mutant no test can kill in the code, not in a lower threshold.** For an equivalent mutant
    (it behaves exactly like the original, such as `value < min` → `value <= min` in a clamp), put
    ``// mutation-gate equivalent `value <= min`: <reason>`` on its line or up to three lines above it. Each
    comment excuses one mutant: the nearest one below it whose replacement is that text. Two identical
    mutants need two comments, and every other mutant on the line still runs and counts. Do not reach for
    `// Stryker disable once <Mutator> : <reason>` for this: Stryker.NET cannot target one mutant, so it
    switches off every mutant of that mutator on the line, killable ones included. Keep it for a line no
    test can reach. On a changed line the comment must open with `Stryker disable once` and be the only
    `Stryker disable` on the line; a plain `Stryker disable` runs to the end of the file and fails the gate. The gate also fails either comment when it gives no reason,
    fails a change whose every mutant is excused (nothing was measured), and lists every excused mutant
    with its reason on the PR for the reviewer. Never ignore a whole method name for `ConfigureAwait`:
    Stryker.NET's `ignore-methods` drops every mutant on the whole call chain, so
    `await db.SaveChangesAsync(ct).ConfigureAwait(false);` lost the removal of the save itself (#348). The
    gate excuses only the `false` to `true` flip inside `ConfigureAwait(` (in `tools/mutation/mutation-report.js`)
    and runs every other mutant on the line. The remaining ignore, `Log*`, lives in
    `tests/MtgEngine.Api.Tests/stryker-config.json`, which a local `dotnet stryker` reads too. A probe
    (#348) showed it hides only the log call and its arguments: a separate `var kept = a * b;` on its own
    line next to a `LogInformation` call is still mutated.
  - The threshold is a plain percentage with no floor for small changes: on a four-mutant diff one
    unexplained survivor fails it. That is deliberate. An equivalent mutant costs one comment, and a floor
    would pass exactly the small fix whose test cannot fail, which is what this gate exists to catch.
  - The check is advisory: it is not in the master ruleset's required checks.
- **Worth having around.** One distinct behaviour per test, a name that states it, deterministic and fast, and
  missed if deleted. No duplicate, tautological or framework-only tests (getters, DI wiring, "should create").
  Delete the ones a change makes redundant.

The pre-merge reviewer checks each of these and treats a weak test as a should-fix.

## Before you commit

`dotnet format --verify-no-changes` and `dotnet build` must be clean (analyzers
and code-style are enforced in-build — warnings fail). `dotnet test` green.
Architecture tests in `tests/MtgEngine.Api.Tests` encode the layering rules
above; if one fails, the design drifted — fix the code, not the test.

CI (`.github/workflows/ci.yml`) runs each gate as its own step: the .NET runtime
floor, the CI script tests and lint, the vulnerable-package check, restore, format,
build, test, and a test summary that lists every skipped test. The checks are scripts in `tools/ci/`, so
the vulnerable-package check runs the same way locally:
`powershell -File tools/ci/check-vulnerable-packages.ps1 -Solution MtgEngine.sln`.
Do not gate on `dotnet list package --vulnerable` alone — it exits 0 when it
finds vulnerabilities.

A change to a script in `tools/ci/` needs a Pester test in `tools/ci/tests/` that fails
without it, and no PSScriptAnalyzer Warning or Error. With PowerShell 7:
`pwsh -File tools/ci/tests/run-tests.ps1` and `pwsh -File tools/ci/lint-scripts.ps1`.
