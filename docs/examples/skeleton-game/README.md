# Throwaway skeleton inspection

Run from the repository root:

```powershell
dotnet run --project docs/examples/skeleton-game/SkeletonGame.csproj
```

This constructs and prints three independent static snapshots using the real domain classes. It is not a game engine, a test suite, or a collection of complete legal decks. The small or empty card collections are intentional; starting-game procedures and prior actions are not simulated. IDs are illustrative local values. Running the example only constructs and serializes data.

The output is one JSON document with a shared `Definitions` collection and named `Snapshots.Commander`, `Snapshots.Modern`, and `Snapshots.StandardBeforeTurn` objects. These are separate games, not successive states or transitions. Definitions remain external to each Game.

## Commander snapshot

Alice has 38 life and Bob has 35. It is turn 5, Alice's precombat main phase, with no current step. Alice's library has Forest above Ornithopter; her hand contains another Ornithopter. Bob has a Forest in his library, an empty hand, an Ornithopter in his graveyard, and a Forest in exile. Every card copy has its own ID and owner.

The battlefield contains permanent-1, owned by Alice and controlled by Bob. Its CardCopyId references copy-7 in Game.CardCopies, whose CardId identifies Ornithopter. All ten declared card copies appear in Game.CardCopies; the card zones reuse those same objects. Alice controls stack-1, a spell referencing a distinct Ornithopter copy, copy-8. That copy is not also in a hand or another zone. Command-zone entries command-1 and command-2 reference copy-9 (Alice's) and copy-10 (Bob's). Game.CommanderCardCopyIds designates copy-7 and copy-10: Alice owns the designated copy on the battlefield even though Bob controls its permanent, while Bob owns the designated copy in the command zone. The command-zone entry for copy-9 is not designated. These Ornithopters illustrate references and designation only; they are not legal commanders, and no legal game state or sequence is claimed. IDs remain opaque so names cannot disguise missing relationships.

## Modern snapshot

Casey has 18 life and Drew has 16. Turn 3 belongs to Casey, with Beginning as CurrentPhase and Upkeep as CurrentStep. The phase explicitly lists Untap, Upkeep, and Draw. CommandZone is null under the current app scope, and CommanderCardCopyIds is empty.

The stack is ordered top first: modern-stack-1 is an activated ability controlled by Drew; modern-stack-2 is a triggered ability controlled by Casey. Both have CardCopyId null because that property identifies a card represented by a spell, not an ability's source. Their separate AbilitySource values identify Permanent modern-source-1 and StackItem modern-source-2. Neither source object appears on this board: these are illustrative identities, not resolvable references or abilities attributed to Forest or Ornithopter. Source history, characteristics, and effects are not supplied. CardCopies, the battlefield, exile, and each player's library, hand, and graveyard are empty to keep this example focused; no legal play sequence leading here is claimed.

## Standard pre-turn snapshot

Erin and Finley have explicitly supplied life totals of 20. CurrentTurn and CommandZone are null, and CommanderCardCopyIds is empty. Both players have empty library, hand, and graveyard containers; the shared battlefield, stack, and exile are empty. This describes the accepted pre-turn shape only, without implementing game setup, supplying decks, or selecting default life totals.

## What the snapshot demonstrates

The player-specific and shared containers connect to Game. Life totals, active player, phase, library order, empty zones, card-copy identity, definition references, and ownership can all be described. Permanent ownership can differ from control. Across the independent examples, CurrentStep is either absent in a main phase or supplied for Upkeep; CurrentTurn can be absent before a turn is established. CommandZone can be present for Commander or absent in the other formats. Spell entries can reference a card copy while ability entries leave that reference absent. The Commander spell leaves AbilitySource null; Modern abilities record typed source identities even when those objects are absent from the board. Commander designation refers to copies independently of zone or controller; non-Commander snapshots retain the empty default designation collection.

## Missing relationships exposed

| Question | What the model supplies | Gap |
| --- | --- | --- |
| How can a consumer inspect an absent ability source? | AbilitySource records Type and Id separately from a spell's CardCopyId | Source history, characteristics, and lookup remain deferred; identity does not promise resolution in the current snapshot |
| How does a consumer resolve card-1? | CardCopy.CardId identifies a shared Card.Id outside Game | Definition lookup behavior and storage remain deferred |

Card definitions are shared outside Game by the agreed model design. The external Definitions wrapper is example scaffolding only; it introduces no production catalog, service, or container model. CardCopy.CardId identifies Card.Id, while lookup behavior and storage remain deferred. Opaque IDs must not be parsed as names or treated as an implicit link.

Tapped status, priority, counters, targets, transitions, visibility, and validation remain deliberately deferred. Serialization prints the complete inspection state and is not a safe player-facing view. Compilation and successful printing demonstrate constructibility only, not gameplay correctness or format legality.

Card-backed permanent, spell, and command-zone references and typed ability-source identities are represented explicitly; lookup behavior and ownership consistency validation remain deferred. Tokens and copies need their own design discussion; this example makes no universal one-card-per-object assumption.
