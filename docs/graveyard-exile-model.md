# Graveyard and exile skeletons

Graveyard contains PlayerId and an immutable collection of existing CardCopy entries. PlayerId references Player.Id. The first entry is the top card and the last is the bottom card. An empty collection represents an empty graveyard. The graveyard remains separate from Player.

Exile contains an immutable collection of existing CardCopy entries shared by all players. It has no PlayerId. Collection order is retained for display only, with no top or bottom. An empty collection represents an empty exile zone. It belongs to the game's Board.

Both are sealed data classes with init-only properties. Each CardCopy retains its OwnerId independently of the container. Face-down status, visibility permissions, links to the source of exile, validation, and behavior are deferred. This slice describes card containers only.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
