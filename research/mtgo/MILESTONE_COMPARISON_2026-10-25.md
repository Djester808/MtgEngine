# MTGO comparison of the new milestones

Compared on 2026-10-25 against repository commit `20619f0f87e5edfaea307854245dd1d08cdcb063`. This is a new comparison of the actual reset implementation. Statements about the September executor in older research are not evidence for current functionality.

## Evidence boundary

This pass directly read retained reconstructed MTGO client methods and rehashed their originating artifacts. It also fetched official MTGO gameplay documentation and release notes. It did **not** run MTGO or observe a server match. Consequently, structural client-contract matches and official documented behavior are established below; full runtime gameplay equivalence is **unverified**. A client request serializer is not the server's rules evaluator.

Client build: **3.4.159.4708**, acquired from the public Daybreak deployment as recorded in `INVESTIGATION.md`. Recomputed artifact SHA-256 values:

| Artifact | SHA-256 |
| --- | --- |
| `artifacts/WotC.MtGO.Client.Model.Play.dll` | `7b16823fbaa9a965de3b9ee69ba727992a9b7b50d1187defadd9ac5a6c688081` |
| `artifacts/MTGOMessage.dll` | `b7135d0ccb2bcaf7b4b1e4dea3e5c59f9e549da894faf6d71ffdbf20040e37d1` |

The saved `reconstruction-file-hashes.json` hashes match the recomputed files for `Game.cs`, `GameCard.cs`, `GameAction.cs`, `CardAction.cs`, `NewCardActionMessage.cs`, `TargetSet.cs`, and `CombatDamageAssignmentAction.cs`. These are ILSpy reconstructions, not original source. `GameCardZone.cs` was additionally inspected but is not established by that original hash register; its current SHA-256 is `f8d9812b43d6be809d8e2278bf39abac04404fc5cb9f5faba7925eefbb5562c2`.

REA origin records: gameplay identity `ev_afdf0063e948620c4708651e233186a75f90260906136f45368175471ad01ff4` in `play-evidence.json`; members/call edges `ev_5c508a6e3992121057eb96955fb197522fc3ed304c4de84eacaa75354286b265` in `play-members-evidence.json`. The MTGOMessage REA member attempt was unavailable due to its metadata budget; its fields below rely on the retained reconstruction and verified binary, not that failed REA result. No new REA session or target process was launched.

## Actual comparison

| Milestone / question | MTGO evidence actually inspected | Current implementation comparison | Result |
| --- | --- | --- | --- |
| Player identity, owner and current controller | `decompiled/GameCard.cs:1054` and `:1066` declare separate controller/owner; received property indices populate them at `:2040–2052`. | `GameObject.Owner`, `InitialController`, and `Controller` remain separate. Zone movement retains physical identity while replacing the object. | Separation matches the client contract. MTGO's persistent physical-card identity and exact zone-change allocation algorithm are not established by these assignments. |
| Personal and shared zones | `GameCard.cs:3115` routes hand/library/graveyard using a player; `:3176` routes battlefield/stack to shared view collections. | `ZoneTopology` has personal hand/library/graveyard and shared battlefield/stack. | Basic shape matches. Do not copy every MTGO display zone: command is routed to a local-player display collection at `:3196`, and exile has display subdivisions. These are not proof of different authoritative rules topology. |
| Hidden information | `Game.cs:2075` applies hand/library/graveyard counts; `GameCard.cs` selects a face-down placeholder when no usable card definition is supplied. | `ZoneStateView.For` emits only counts for opponents' hands and all libraries; it does not expose physical IDs or old/new links. | Compatible conservative projection, not a verified replication of all MTGO reveal/inspection lifetimes. Persistent reveal/look permissions, object tracking through shuffles, and reconnect views remain unverified. |
| Active player, priority player and chooser | `Game.cs:1596` sets priority from incoming gameplay status; `:2122` sets active player separately; `:2506–2514` creates a prompt using the received prompted player and timestamp. | `TurnExecution`, `TurnState`, `PriorityState` and pending-choice models separate these concepts. | Structural match. Full chooser execution/resumption is still absent from the closed subset. |
| Holding priority / automatic yielding | Official [Gameplay: Tips and Tricks](https://www.mtgo.com/getting-started/getting-started-tips-tricks) documents stops, automatic yields and retaining priority while putting another action on the stack. | `Act` checkpoints the acting player; explicit `Pass` controls succession. | The explicit-control path aligns. There is no MTGO-like configurable stops/yields policy, which belongs above the rules core. Do not remove legal priority windows merely to imitate default UI auto-passing. |
| Action submission freshness | `CardAction.cs:238–241` creates `NewCardActionMessage` with `Timestamp`; `NewCardActionMessage.cs:37` exposes `GameStateTimestamp`. `GameAction.cs:179–181` sends the request. | `CastChoice` identifies cards/targets/payment but carries no expected state revision. Immutable continuations can be replayed by a caller unless a future session serializes them. | Concrete missing client/session contract. The MTGO server's exact stale-request policy is unknown; the timestamp field alone does not prove its rejection rules. |
| Offered actions and target choices | `GameCard.cs:3295–3409` constructs actions/targets from received property lists. `TargetSet.cs:206–209` checks legal membership and maximum count; `:327` checks minimum fulfillment; `:422` filters cross-target requirements. | `BasicActions` rechecks its fixed single-target forms, but `ZoneStateView` has no legal-action list or per-choice candidate/count model. | Legal validation exists for the small subset. Multi-target relationships, modes, asynchronous selection and a usable action-projection protocol are missing. |
| Casting and mana choices | Official tips document tapping during payment, cancellation, and limited undo of mana actions. | `Cast` atomically validates full targets/payment and optional land taps; `ActivateMana` is immediate. | Outcome-level baseline is compatible; interactive casting cancellation, undo and payment continuation are absent. Do not label atomic rollback as verified UI cancellation parity. |
| Combat assignments | `CombatDamageAssignmentAction.cs:33–40` stores total limits; `:63–84` sends target/amount pairs in a damage-assignment message. Its `TryValidate` at `:43` throws `NotImplementedException`. | `CombatDamageAssignment` carries attacker/blocker/player amounts and validates them in `BasicCombat.DealDamage`. | Payload shape agrees. The unimplemented MTGO method cannot certify lethal, trample, or keyword rules. |
| Damage-order rule version | Official [November 12, 2024 patch notes](https://www.mtgo.com/news/mtgo-blog-111224), Duel Scene section, state that damage assignment order was removed. | `BasicCombat.DealDamage` permits arbitrary nontrample splits among blockers; `BasicCombatTests.Damage_split_is_explicit_atomic_and_does_not_require_lethal_before_another_blocker` exercises this. | Matches documented deployed behavior. Retained class/property names containing “order” must not be used to reintroduce obsolete damage-order rules. |
| Loss, winner and multiplayer scheduling | Incoming status fields include player information; `Game.cs:1792` participates in recognizing eliminated player display state. | `BasicCombat` calculates losses and removes owned objects; `TurnExecution` skips departed priority/turn recipients. | No recovered server loss algorithm or observed multiplayer match verifies these semantics. Current cross-player-control departure rejection and lack of Commander behavior remain explicit gaps. |
| Flying/reach, vigilance, haste, defender, menace | Client property/ability representations do not supply recovered authoritative legality algorithms. | Explicit registered keyword checks plus local conformance tests. | **Runtime parity unverified for each family.** |
| Trample, deathtouch, lifelink, indestructible | Damage choice serialization establishes choices, not server damage/destruction calculation. | Explicit assignment, damage, life gain and checkpoint logic with local tests. | **Runtime parity unverified for each family.** |
| First strike / double strike | Phase and prompt state are received; no complete authoritative damage-step scheduler recovered. | Two damage steps, intervening priority, remembered first-strike participants, local tests. | **Runtime parity unverified for each family.** |

## Required observed scenarios before declaring parity

Record client version, date, exact cards, initial state, per-action actor/phase/priority, choices, visible zones, life/damage, and resulting state. Preserve screenshots/video/logs that do not expose account credentials. Reproduce the same sequence against MtgEngine with full control/stops enabled where applicable:

1. Draw, hand-to-stack-to-battlefield, bounce and recast; opponent hidden-hand observation and permission loss after a face-down card moves.
2. Retain priority after casting; add a response; consecutive passes resolve only the top object, then return priority correctly. Repeat across three/four MTGO seats.
3. Select a target, remove it with a response, and verify the earlier spell does not follow the physical card into its new object. Compare casting cancellation and mana undo separately from resolution.
4. Attack/block; bounce the only blocker before damage; compare no-trample and trample results. Split nontrample damage below lethal among multiple blockers.
5. Test flying against ground/reach/flying; haste versus summoning sickness; vigilance versus already tapped; defender with haste; menace with one versus two blockers and one removed after declaration.
6. Compare deathtouch/trample assignment, simultaneous lifelink that prevents a loss, indestructible versus lethal damage and zero toughness.
7. First-strike blocker kills an attacker before ordinary damage; double strike with a response between damage steps; remove the only first striker before damage begins; marked damage plus indestructible across both steps.
8. Simultaneous lethal player damage, failed draw, active-player departure and surviving multiplayer turn order.

These are an acceptance checklist, not claims that those MTGO runs occurred. Existing 893-test success is internal verification, not an observed-client pass count.

## Documentation-derived regression additions

`tests/MtgEngine.Rules.Tests/ClientDocumentedCombatTests.cs` now encodes the official Arena November 11, 2024 example: a 4/4 blocked by a 2/3 and final-stat 8/6 assigns 3 and 1 damage. The test explicitly seeds the post-buff statistics because temporary modifications and Fanatical Strength are outside the closed subset. It verifies the small blocker's death, the large blocker's survival with one damage, and the attacker's death after simultaneous damage. A second case checks a 2/2 nonlethal split as a consequence of MTGO's documented removal of assignment order. These are published-example regressions, not live differential captures. This worker did not run builds/tests; joint verification belongs to the parent integration pass.
