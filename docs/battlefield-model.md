# Battlefield skeleton

Battlefield contains an immutable Permanents collection of Permanent entries. It is shared by all players and has no PlayerId. Collection order is retained for display only, with no top or bottom. An empty collection represents an empty battlefield.

Each Permanent contains a required Id, OwnerId, and ControllerId. Id identifies the permanent. Both player references point to Player.Id; the owner and controller may be different players.

Nullable CardCopyId references CardCopy.CopyId in Game.CardCopies. The permanent keeps its own identity distinct from the copy's identity. Null means no card-copy reference was supplied; it does not by itself identify a token. For a card-backed permanent, OwnerId is intended to agree with the copy's OwnerId, without enforcement or lookup behavior.

Board has a required Battlefield property, connecting the skeleton through Game.Board.Battlefield. Battlefield and Permanent are sealed data classes with init-only properties.

Tokens, tapped status, counters, damage, attachments, other permanent details, validation, and behavior are deferred.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
