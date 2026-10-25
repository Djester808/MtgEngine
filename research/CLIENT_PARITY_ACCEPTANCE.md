# MTGO / Arena acceptance status

Comparison date: 2026-10-25. Implementation baseline: `20619f0`.

The milestones are implemented and internally tested, but **not accepted as
MTGO/Arena gameplay parity**. The earlier completion reports omitted this required
acceptance gate. Rules-derived tests and passing builds do not replace it.

## Evidence obtained in this comparison

- [MTGO comparison](mtgo/MILESTONE_COMPARISON_2026-10-25.md): rehashed the retained
  3.4.159.4708 Play and Message assemblies, verified seven reconstructions against
  their saved hashes, and traced actual client action/state methods. Consulted
  official MTGO gameplay guidance and deployed combat-rule patch notes.
- [Arena comparison](arena/MILESTONE_COMPARISON_2026-10-25.md): detected that the
  installed client changed to 0.1.14589.1332174. Reconstructed ten selected types
  from the current assemblies using existing ILSpy, retained source/output hashes,
  and compared request, payment, targeting and combat-state paths. Six selected
  reconstructions are unchanged from the prior inspected build.
- Added two independent regressions derived from official product documentation:
  Arena's 4/4 attacker versus 2/3 and final 8/6 blockers, and MTGO's removal of
  damage assignment order. These are published-example checks, **not live captures**.
  The Arena example seeds final buffed stats because the temporary buff itself is
  unsupported; it makes no claim to implement Fanatical Strength.
- No recovered proprietary code is copied into the engine. Reconstructed client
  files and binaries remain ignored research artifacts. Client parsers and request
  serializers do not establish how the remote rules servers adjudicate a match.

## Per-milestone acceptance matrix

| Milestone | Comparison completed | Concrete remaining gaps | Live acceptance |
| --- | --- | --- | --- |
| State and zones | Object/owner/controller separation, zone membership and hidden counts compared to client methods. | Reveal lifetimes, hidden-object tracking and reconnect behavior need observations. | Unverified: draw/cast/resolve/bounce/recast and both viewers' disclosure. |
| Turns, priority and stack | Distinct active/priority/deciding player and response categories compared; MTGO stops/hold-priority documented. | The new session supplies correlated requests, offered actions and bounded stop/yield preferences. Durable reconnect and live comparison remain outstanding. | Unverified: held priority, LIFO responses, passes, step transitions, cleanup, multiplayer. |
| Basic actions | Actual MTGO target/action construction and current Arena target/payment requests compared. | The new session supplies staged targets/payment, cancel, basic-land mana undo and legal candidates. Broader costs/abilities remain unsupported. | Unverified: land limits, mana production/payment, canceled cast and stale-target resolution. |
| Combat and completion | Attack/block/damage request payloads and public state compared; documented multi-blocker examples added to tests. | Broader combat requirements, Commander and departure under cross-player control unsupported. | Unverified: real declarations, damage, losses, draw outcomes and surviving-seat scheduling. |
| Evergreen keywords | Current client combat request paths inspected. Registry/metadata are not outcome evidence. | Live checks required for every family listed below. | Unverified for all keyword families. |

Keyword scenario groups that must each retain actual client evidence:

1. Flying versus ground/reach/flying; reach does not itself prevent ground blocks.
2. Same-turn haste attack, vigilance attack tap state, already-tapped attacker,
   defender with haste, menace with one/two blockers and a blocker removed later.
3. Trample after blocker departure; marked damage; deathtouch lethal assignment;
   damage split across multiple blockers and defender.
4. Lifelink applied with simultaneous damage before player-loss checks, including
   multiple damage recipients and zero damage.
5. First-strike blocker kills attacker, priority between strike steps, bounce a
   double striker between steps, remove only first striker before damage, marked
   damage across double-strike steps.
6. Indestructible versus lethal/deathtouch damage, zero toughness, and bounce.

## Verified projection correction (`d6e5a17`)

Arena's current `GreInterface` consumes turn/priority, mana, marked damage,
summoning sickness, attack/block relationships and game result. Our engine tracked
these but its designated `ZoneStateView` omitted them. The view now carries those
public categories (aggregate mana for the supported subset), with four independent
projection tests. Departed/removed combat objects are filtered; an empty blockers
entry retains blocked status without leaking a hidden card's new identity. Internal
outcome reason strings and private choices are excluded. These additions are a
client-contract correction, not a claim that Arena's server outcomes were observed.

The subsequent [player interaction contract](PLAYER_INTERACTION_CONTRACT.md) addresses
the bounded request/session and offered-action gaps. It requires a trusted host to
authenticate principals. Gameplay endpoints remain disconnected.

## Runtime blockers and next capture

The Computer Use attempt to launch installed Arena returned **"Computer Use app
approval timed out"**. No Arena or MTGO window was available in the follow-up window
inventory. The user was asked to open/sign in to Arena and indicate whether MTGO
is available. No authentication, purchases, matches or client settings were changed.
Existing Arena Player.log and Player-prev.log contain no GameStateMessage or
PerformAction/DeclareAttackers/AssignDamage response records in the bounded scan,
so they cannot supply a substitute match trace.

REA MCP tools were absent. A diagnostic-only CLI call reported missing Codex
registration and an unsupported Node version for current REA 6.8.0. No configuration
or runtime upgrades were made. Existing ILSpy and integrity-checked evidence allowed
the static comparison to proceed. These tooling limits do not prevent future normal
client observation once an accessible signed-in game is available.

For each live scenario, record client build/date, exact cards and initial state,
actor and full-control/stops settings, inputs, before/after zones/life/damage,
priority/phase and result. Keep account identifiers and credentials out of artifacts.
Replay the same scenario against the independent engine. Mark a row passed only
when both traces agree; record and fix discrepancies with a failing regression.
Use MTGO for three/four-player cases; the inspected Arena paths do not establish
multiplayer parity.

## Official published comparison sources

- [Arena November 11, 2024 announcements](https://www.magic.wizards.com/en/news/mtg-arena/mtg-arena-announcements-november-11-2024)
  describe the two-blocker damage example. The regression checks the resulting
  damage split from the published final stats; it does not replay the buff spell.
- [MTGO November 12, 2024 patch](https://www.mtgo.com/news/mtgo-blog-111224)
  confirms deployment of the removal of damage assignment order.
- [MTGO gameplay tips](https://www.mtgo.com/getting-started/getting-started-tips-tricks)
  establish stops/yields and interactive payment/undo features separately from core
  rules sequencing.

These sources are product documentation, not observations of this user's clients.

## Verification of this comparison change

Release solution build passed with zero warnings/errors. Full regression suite:
158 Rules tests, 5 Cards tests, 736 API tests, **899 total**, no failures or skips.
Six tests were added: two documented-combat examples and four projection contracts.
Full solution format verification and `git diff --check` passed. This validates
the independent implementation changes; it adds no live-client pass claims.
The comparison and projection changes were committed as `d6e5a17` locally.
The subsequent interaction implementation passes 919 tests (178 Rules, 5 Cards,
736 API); this does not change the live acceptance status above.
