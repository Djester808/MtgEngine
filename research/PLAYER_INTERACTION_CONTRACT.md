# Player interaction contract

Implemented 2026-10-25 in `MtgEngine.Rules/Sessions`. This extends the registered
basic-card subset; it does not enable gameplay endpoints or interpret arbitrary
card text. The implementation is independent of proprietary client code.

## Evidence and acceptance

The [MTGO comparison](mtgo/MILESTONE_COMPARISON_2026-10-25.md) identifies state-bound
actions, target candidate groups, interactive payment/undo and stops/yields.
The [Arena comparison](arena/MILESTONE_COMPARISON_2026-10-25.md) identifies
`BaseUserRequest` state/response correlation and staged target/payment requests.
These inspected client contracts motivate the independent session design. The
per-session lock, exact revision policy and viewer-specific one-use request IDs
are our implementation choices, not assertions about either remote server.
Casting stages follow the local Comprehensive Rules 601.2; priority follows 117;
rollback is restricted to reversible basic-land mana and canceled proposals.

Live MTGO/Arena behavior remains **unverified**. The
[acceptance matrix](CLIENT_PARITY_ACCEPTANCE.md) retains the required live captures.

## Host boundary

A trusted host creates a `PlayerSession` from validated setup, registered cards,
and a complete subject-to-seat mapping. `View` and `Submit` take an authenticated
`ClaimsPrincipal` separately from commands; the host must authenticate it and must
never deserialize a principal supplied by a player. Exactly one NameIdentifier
claim must match a bound seat. No command can select its actor.

Every envelope carries game ID, revision and the submitting viewer's request ID.
Each successful submission increments the revision and rotates all viewer request
IDs. Wrong-game, stale, duplicate, wrong-actor and illegal submissions leave the
published state unchanged. A per-session lock serializes concurrent submissions.
Preferences may be changed by a waiting seat and also invalidate older requests.
Rejections use fixed safe messages and typed reasons.

This is an in-memory library host, not JWT authentication, a wire format, persistence,
reconnect recovery, a spectator service or an HTTP/SignalR integration. A future
transport needs bounded DTO validation, authentication and lifecycle management.

## Decisions and casting

Only the deciding viewer receives prompts. Candidates cover priority actions,
targets, basic-land mana sources, attacks, blocks, damage splits and cleanup
discards. The core validates complete submissions again: candidate membership
alone cannot establish that a combination of blocks or damage is legal.

Beginning a cast moves its card to the public stack with a fresh object ID and
closes priority. Target selection precedes payment; no other player's gameplay
command can interleave. Payment uses explicit colored/generic mana and atomically
finishes casting before priority resumes. Cancel restores the pre-proposal state
and retains allocation counters so an exposed ID is never reused. Selected public
targets are projected without following a departed target into a hidden zone.

Mana undo restores only reversible basic-land activations within the current
decision or payment stage. Pass, land play, beginning/completing a cast, resolution
and turn decisions clear the ordinary undo history. It cannot rewind a completed
cast, draw, combat damage or another player's decision. Cleanup asks the active
player for exactly the excess cards, including their final graveyard order.

## Priority preferences

Manual full control is the default. Explicit auto-pass applies only to an empty
stack and respects separate own-turn/opponent-turn step stops. Full control
overrides auto-pass. Pending mana undo holds the decision open. Stack responses,
casting choices, combat declarations, damage choices and required discards always
stop. Persistent yields to particular spells/abilities, auto-payment, timers and
client-specific keyboard controls are not implemented.

## Verification

Release solution build: zero warnings/errors. Full regression suite: 919 passing
tests, none skipped (178 Rules, 5 Cards, 736 API). Twenty session cases cover
authentication, replay/stale requests, concurrent submissions, hidden choices,
staged casts, cancellation/allocation identity, payment/undo, LIFO stale targets,
priority policy, combat candidates/damage, cleanup, three/four-player scheduling
and a cast-to-combat game win. Build/test evidence is independent-engine evidence;
it does not substitute for live client traces.
