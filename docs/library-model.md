# Library skeleton

The agreed library model contains a player identifier and an ordered collection of card copies. The first entry is the top card; the last is the bottom card. An empty collection represents an empty library.

Each card copy contains its own unique CopyId, a CardId referring to the existing shared card definition, and a required OwnerId referencing Player.Id. Two Forest copies have different copy identifiers but may share the same card identifier. Ownership stays with the copy independently of its container. These identifiers describe the intended relationship; the skeleton does not validate uniqueness or resolve references.

The library and card copy are sealed data classes with init-only properties. The card collection is immutable, following the existing card skeleton. Drawing, shuffling, searching, ownership changes, validation, persistence, and endpoints are deferred. CardCopy has no ControllerId; control remains on Permanent and StackItem. No position, count, or additional game-state properties are introduced.

Verification is compilation with repository analyzers and review against these agreed properties. No behavior or property-assignment tests are added.
