# Arena comparison of the new engine milestones

The ledger compares baseline `20619f0`. The subsequent working-tree correction adds
public turn/priority, aggregate mana, damage, summoning sickness, combat and result
fields to `ZoneStateView`; see [acceptance status](../CLIENT_PARITY_ACCEPTANCE.md).
The projection omissions below describe the compared baseline and motivated that fix.

Inspected 2026-10-25. Engine baseline: `20619f0` (the newly written state/zone,
turn/priority, basic-action, combat and keyword implementation). This comparison
does not import conclusions about the deleted September executor.

**Result: partial static comparison; runtime gameplay parity remains unverified.**
The retained Arena client demonstrates state/identity, requests, targeting,
payment and combat presentation contracts. It does not contain an established
authoritative evaluator for the keyword outcomes we need to compare. The current
installation changed since the retained reconstruction, so ten selected types
were freshly reconstructed from the current installed assembly. Neither passing
our own tests nor finding a client member named after a keyword verifies parity.

## Evidence identity and reproducibility

The retained inspection and ILSpy reconstructions describe installed package
`0.1.14517.1329972` (version-file date `10/6/26`). The inspected current version
file at `C:/Program Files/Wizards of the Coast/MTGA/version` now declares
`0.1.14589.1332174`, date `10/13/26`. This is an installed-package declaration,
not a check of the latest online release.

SHA-256 values read directly from the installed files on this pass:

| Artifact | Retained reconstruction source hash | Current installed hash |
| --- | --- | --- |
| SharedClientCore.dll | `42f2fb5f062ccc6098182a902d411746070759a404e875b6e0aac44d3b7ccc6e` | `aceb0cd5004b322ceb59b28b0ad44ec799b3d47a46666b17a50150da5449e392` |
| Core.dll | `3e85d45e88b10a2fd3841e3abe6f5b37a17e0c42d360c93988e2270b4fdc858a` | `48347a833961d311da7a3ccdecc6116f3ee75b6db8fa313b1871aecea8b54e85` |
| Wizards.MDN.GreProtobuf.dll | `7ca28480089cc2b21417abfea82b9c8721ff855f0369966858d70d58f2afcdae` | `9569420c5ba7f6b33316d74d8208ffa29a872ab96566a45fe26cd63cf1e75306` |

All 28 files listed in `reconstruction-file-hashes.json` were rehashed; all
matched that manifest, including the empty `AbilityCategory.cs` entry. An empty
file is no positive category evidence. This validates retained-file integrity,
not current-build equivalence. `MtgZone.cs` and `MtgCardInstance.cs`, added later
to the ignored reconstruction directory, are not in that manifest; conclusions
below use the verified `GreInterface.cs` method bodies instead.

Retained REA identity evidence:

- Core: `ev_bd684882bab1bf4f56b9cd432f17edb4669767d2e2420cf96e4eedf3c54633fa`.
- SharedClientCore: `ev_abe9c0da200151de52762617c060e026fe3026430280be343df4a24a9b092d2e`.
- Selected shared members/call anchors:
  `ev_99270613b579e92d6cc431fa8d639036b41fbf27d7ab6d4000c4ef2ea6853b54`.

### Current-build reconstruction

Used the existing `research/mtgo/tooling/ilspycmd.exe`, version `11.1.0.9782`,
after reading its help. The command pattern was:

```powershell
ilspycmd.exe --disable-updatecheck -r 'C:/Program Files/Wizards of the Coast/MTGA/MTGA_Data/Managed' -t 'GreClient.Rules.TYPE' 'C:/Program Files/Wizards of the Coast/MTGA/MTGA_Data/Managed/SharedClientCore.dll'
```

Ten selected types were reconstructed into the new ignored directory
`research/arena/current-comparison-decompiled`; historical files were preserved.
The first GreInterface call used an incorrect namespace and failed; the corrected
`GreClient.Rules.GreInterface` call succeeded. No ignore-errors flag was used.

| Current reconstructed file | SHA-256 | Comparison with retained file |
| --- | --- | --- |
| ActionsAvailableRequest.cs | `a507ebbc2f4c1b7b413fe043dc41800a0590fa5ed643c4e1a92649fa9185612b` | Identical |
| AssignDamageRequest.cs | `6484fe42fc484be29b85bb325eb5cb96d498cc33a2416379c47dc6f1278fa615` | Newly selected |
| BaseUserRequest.cs | `904ca39cc88705b4b776dd698d9c4d11cad0d30df81b02c8060330b34d30cd1c` | Identical |
| DeclareAttackerRequest.cs | `3e4b076d5b555ce697aa5c099b9ff9df3922e858bdcad15232afe6f8d8dcecff` | Newly selected |
| DeclareBlockersRequest.cs | `ae2a9df56cc83cde00ed4a3b8d2ec2dca3e0690657ad2dd9f7764982a9eb8338` | Newly selected |
| GreInterface.cs | `9caad39b83478dbcc34a9a8825b0ee09ecc049b743610ccfb10082e9104879ba` | Identical |
| PayCostsRequest.cs | `67ce9038b130983af754fb77a1c8a368bf2162d3a1fc3ed4bd50b1586c3a977c` | Newly selected |
| PayCostsRequestTranslator.cs | `7c5223047311413b3344cce2f7b876aa2f491de3e57a248df4c6c5592ff17d35` | Identical |
| RequestTranslatorBase.cs | `18fb3b74bb92290022b24bfca6c73357b0dffb62f74a17d05a7b153a9490ca89` | Identical |
| SelectTargetsRequest.cs | `be4e3c4a928bde4a6efee24305cf4da0b8f290985e5eb3b61d590b9baddfd61f` | Identical |

Methods and line numbers below refer to the freshly reconstructed files above
unless explicitly called historical. They are not original source. The ten
proprietary reconstructions are ignored by Git. No target code, match, or recovered
code was executed in this static pass, and no client configuration was changed.
The old REA IDs authenticate the retained evidence only; these current ILSpy
results are bound by the current assembly and output hashes above, not new REA IDs.

## Comparison ledger

| Milestone / question | Actual client evidence inspected | Current implementation comparison | Finding |
| --- | --- | --- | --- |
| Stable object identity, ownership and control | `GreInterface.ParseFullGameStateMessage`, lines 319–342, copies zone IDs, object instance IDs, owner/controller seat IDs and summoning sickness independently. | `GameObject`, `ZoneKey`, `GameSetup` and `ZoneTransitions` distinguish physical identity, current object identity, owner and controller. | Compatible structural separation. Exact zone-change ID lifetime is **not** proved by this parser; observe a card moving through zones. |
| Hidden zone disclosure | The same parser distinguishes `ZoneInfo.ObjectInstanceIds` from visible `GameObjectInfo`; full-state event generation at lines 1724–1742 synthesizes unknown-card placeholders where the ID has no visible card data. | `ZoneStateView.For` emits only counts for libraries/opponent hands, with no placeholder IDs. It has no general hand-reveal/inspect permission. | Deliberate stricter disclosure, not a rules error. UI identity/reveal behavior is not at Arena feature parity; never expose physical IDs merely to copy client placeholders. |
| Turn, priority and requesting player | Parser lines 560–566 reads turn number, current/next phase and step, deciding player and active player separately; request translators attach the current interaction. | `TurnExecution` separates active player, priority holder, turn action, checkpoint and resolver. `ZoneStateView` projects none of the turn/decision fields. | Internal separation broadly aligns. User-visible turn/priority interaction is incomplete, and pass/stop behavior is unverified. |
| Request freshness / consumption | `BaseUserRequest` constructor lines 42–49 puts incoming `GameStateId` and `MsgId` into response `GameStateId` and `RespId`. `Submit`, lines 101–105, invokes then clears `OnSubmit`. `RequestTranslatorBase.SetCurrentRequest/ClearCurrentRequest/OnInteractionSubmitted`, lines 45–68, detach old callbacks and queue one response. | Public immutable `TurnExecution` operations have no state revision/request nonce and can be called again against an earlier continuation. Documentation delegates latest-state serialization to a future host. | Concrete missing session contract. A prior state can still produce another valid branch. Do not present engine primitives as a network-safe Arena-style action boundary. Client code does not establish the remote server's exact stale-response policy. |
| Legal actions and passing | `ActionsAvailableRequest` constructor copies both available and inactive actions, finds pass among supplied actions, and `SubmitAction`/`SubmitPass` encode distinct auto-pass settings. | `BasicActions` validates directly submitted land/mana/cast operations. There is no viewer-safe legal-action list, inactive reason, full-control/auto-pass/stop policy or pass setting. | Confirmed feature gap. Explicit priority is a rules primitive; it is not observed Arena input timing or automatic yielding. |
| Casting and target selection | `SelectTargetsRequest` consumes supplied target sets, updates a target with `SelectTargetsResp`, and separately sends `SubmitTargetsReq`. | `CastChoice` supplies all targets and payment atomically. Resolution rechecks targets internally. | The small synchronous API can model final decisions, but staged casting, cancellation and request resumption are absent. These client methods do not verify server target legality or fizzle semantics. |
| Mana/payment | `PayCostsRequest` builds child selection, action, effect-cost and auto-tap requests and forwards their responses, including cancel and undo. `PayCostsRequestTranslator.Translate` creates a pending interaction. `SetupManaPaymentConditionAbilities` consumes received auto-tap solutions and the top stack card. `GreInterface` lines 274–279 projects individual mana objects and IDs. | `BasicMana` stores aggregate six-color pools and validates an exact payment; `CastChoice.ManaSources` taps explicitly selected basic lands. `ZoneStateView` contains no mana. | Narrow payment support is clear. Auto-tap choices, individual/restricted mana, payment continuation and undo are not Arena-parity features. Exact payment outcomes still need matched game scenarios. |
| Attack/block/damage choices | Current `DeclareAttackerRequest` consumes supplied attacker candidates, restrictions, requirements, costs and a submit permission; update and final submit use separate message types. `DeclareBlockersRequest` similarly separates update/submission. `AssignDamageRequest` copies supplied `DamageAssigners`, then sends the submitted assignment list. `GreInterface` lines 335–409 copies attack/block state, damage and block relationships. | `BasicCombat` supports player attacks, one-attacker-per-blocker declarations, explicit damage splits and separate strike steps. | Corresponding decision categories exist, but engine declarations are one-shot and lack supplied candidate/prompt contracts. Client request objects do not calculate legal blockers or combat outcomes. Outcome parity remains **unverified**. |
| Combat visibility | The parser stores actual damage and attack/block relationships and generates change events for each, at lines 1163–1195. | `ZoneObjectView` has tapped/phased/face-down and printed data, but no damage, summoning sickness, combat assignments, current keywords, or selected targets; player view lacks outcome/status. | Confirmed projection gap even within supported gameplay. A player cannot reconstruct a damaged double-striking combat sequence or game completion from the designated new view alone. |
| Keyword semantics | Current `GreInterface` receives characteristic and damage data; the selected combat request types submit decisions over supplied candidates. Historical `AbilityPrintingData` also reads ability metadata/relationships, but was not freshly reconstructed in this pass. | `BasicCard.Keywords` is an explicit server-authored set; `BasicCombat` independently implements the listed families. | Metadata and naming are **not evidence** that our flying, menace, trample, lifelink, deathtouch, strike or indestructible results match Arena. Every family's gameplay comparison remains unresolved without recorded or live matching cases. |
| Game completion | `GreInterface` accepts incoming `GameInfo` and player status, rather than adjudicating all losses in the traced parser. | `BasicCombat` adjudicates life/empty-draw losses and emits an internal outcome; `ZoneStateView` omits it. | Internal subset exists, but a winner/draw is not visible through the designated projection and Arena outcome parity is unverified. |

These are scope/contract findings, not a recommendation to restore the previous
executor, to copy proprietary reconstructed code, or to weaken hidden-information
boundaries. No production code was changed by this comparison.

## Required matched gameplay cases

Each row needs an Arena build/date, selected cards/starting board, input sequence,
visible before/after evidence, relevant priority stops, and the matching independent
engine regression. Record observer/owner perspective for hidden information. A test
must cite its actual observation; do not label rules-derived expected values as
Arena observations.

| Area | Minimum scenario | Status in this static pass |
| --- | --- | --- |
| Zones | Draw, cast, resolve, bounce, recast; inspect owner/opponent hand and graveyard order. | Unverified runtime. |
| Turn/priority/stack | Two instants responding to one creature spell; resolve one item then respond; pass with empty stack; empty combat and cleanup. Use full control to separate auto-pass from rules. | Unverified runtime. |
| Actions/payment | Play one land; reject second; tap for mana without stack; cast with exact costs; cancel payment; bounce the selected target before resolution. | Unverified runtime. |
| Flying/reach | Flying attacker against ground, reach and flying blockers; reach attacker against ground. | Unverified runtime. |
| Haste/vigilance/defender/menace | Same-turn attack, tapped restriction, vigilance untapped attacker, defender rejection, zero/one/two blocker declarations and removal of one menace blocker. | Unverified runtime. |
| Trample/deathtouch | Split damage across two blockers, excess to player, one lethal point with deathtouch, marked damage and indestructible blockers, all blockers removed before damage. | Unverified runtime. |
| Lifelink | Multiple combat recipients; simultaneous life gain saves a player otherwise reduced to zero; zero damage gains no life. | Unverified runtime. |
| First/double strike | Early-striking blocker kills attacker, response between steps removes double striker, marked damage carries to second step, trample spills after blocker dies. | Unverified runtime. |
| Indestructible | Survives lethal/deathtouch damage, remains damaged, does not survive zero toughness, can be bounced. | Unverified runtime. |
| End game | Combat lethal, simultaneous lethal/draw, empty-library draw; record actual result and loss timing. | Unverified runtime. |

Multiplayer three/four-seat scheduling is not covered by the inspected two-client
Arena tutorial path. Prefer MTGO evidence for that portion and label Arena coverage
not established. Server algorithms, arbitrary cards, layers, replacements, triggers
and control-effect departure also remain outside the evidence established here.
