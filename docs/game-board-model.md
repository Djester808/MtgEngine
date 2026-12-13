# Game and board skeletons

Game contains a required Id, Type, immutable Players collection, and Board. Type is a GameType value: Commander, Standard, Modern, or Legacy. Board describes the table's zones, not just the battlefield.

Game.CardCopies is an immutable collection of all card copies in the game, including those represented by permanents. Existing card zones continue containing CardCopy objects. These entries are intended to describe the same copies as the game collection; reference resolution, consistency checks, and conversion of zones to IDs remain deferred. The collection is not a zone.

Card definitions remain shared outside Game. Each CardCopy.CardId identifies a shared Card.Id; Game does not carry a CardDefinitions collection. Definition lookup behavior and storage remain deferred (see card-model.md).

Game.CommanderCardCopyIds is an immutable collection of strings referencing CardCopy.CopyId in Game.CardCopies. It defaults to empty and is left empty for non-Commander game types by convention. Designation is independent of current zone and controller; the referenced copy supplies OwnerId. Presence in the command zone does not designate a commander. The skeleton adds no commander count limits, eligibility or format legality checks, reference resolution, or validation.

Board contains immutable Libraries, Hands, and Graveyards collections, plus required shared Exile, Stack, and Battlefield objects. Its nullable CommandZone is supplied for Commander in the current app scope (see command-zone-model.md). The player-specific zones refer to players through their existing PlayerId properties and remain separate from Player. No zone-to-player validation or automatic zone creation is included.

Both models are sealed data classes with init-only properties. Game.CurrentTurn is nullable and connects to the separate Turn and Phase structures (see turn-model.md and phase-model.md). Format rules, priority, game status, validation, and behavior are deferred.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
