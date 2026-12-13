# Hand skeleton

The agreed hand model contains a player identifier and an immutable collection of existing CardCopy entries. PlayerId references Player.Id. Each entry retains its individual CopyId, shared CardId, and OwnerId. An empty collection represents an empty hand.

Collection order is retained for display only; the hand has no top or bottom. Hand remains separate from Player, following the library's relationship pattern.

The hand is a sealed data class with init-only properties. Card count, hand-size limits, visibility rules, validation, and behavior are deferred.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
