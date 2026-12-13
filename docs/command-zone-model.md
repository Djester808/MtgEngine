# Command-zone skeleton

CommandZone contains an immutable Items collection of CommandZoneItem entries shared by all players, with no PlayerId on the container. Collection order is for display only, with no top or bottom. An empty collection represents an empty command zone.

CommandZoneItem contains a required Id and nullable CardCopyId referencing CardCopy.CopyId in Game.CardCopies. The entry keeps its own identity distinct from the copy. Null means no card-copy reference supplied and does not classify the entry. A referenced copy already records its OwnerId; no duplicate ownership property is added to the entry. Entry categories, control relationships, lookup, validation, and behavior are deferred. Both types are sealed data classes with init-only properties.

Commander designation is recorded separately in Game.CommanderCardCopyIds, an immutable collection referencing Game.CardCopies. It remains independent of zone and controller, with ownership supplied by the referenced CardCopy. An entry's presence in CommandZone does not designate it as a commander. The designation collection defaults to empty and is left empty for other game types by convention; no commander count, eligibility, or consistency checks are implemented.

Game has a required Type using GameType: Commander, Standard, Modern, or Legacy. Board.CommandZone is nullable. The agreed app scope supplies a command zone for Commander and leaves it null for the other game types. This is a scope limitation, not a claim that Magic's command zone only exists in Commander.

The skeleton neither creates the zone automatically nor validates its presence against Game.Type. Format rules and automatic setup remain deferred.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
