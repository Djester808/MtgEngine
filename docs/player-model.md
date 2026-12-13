# Player skeleton

The agreed player model represents a participant in one game. It contains an identifier, a display name, and an integer life total. All three must be supplied during construction; no starting life total is assumed.

The player's identifier is separate from an app account identity. A library remains a separate object whose PlayerId refers to this identifier; Player does not also contain a library.

The player is a sealed data class with init-only properties, consistent with the existing skeletons. Account linkage, other zones, counters, turn status, validation, and behavior are deferred.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
