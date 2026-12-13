# Stack skeleton

The agreed stack model is a shared container with an immutable Items collection of StackItem entries. The first entry is the top and the last is the bottom. An empty collection represents an empty stack. The container has no PlayerId; it belongs to the game's Board.

Each entry contains a required Id, ControllerId, and Type. Id identifies the entry independently of a card copy. ControllerId references the controlling player's Player.Id; multiple entries may reference the same player. Type is one of Spell, ActivatedAbility, or TriggeredAbility.

Nullable CardCopyId references CardCopy.CopyId in Game.CardCopies for the card represented by a spell entry. Activated and triggered ability entries leave it absent; it is not an ability-source reference. Null only means no reference supplied and does not classify an entry as a copied spell. ControllerId remains independent of the card copy's owner. These conventions are not validated by the skeleton.

Nullable AbilitySource records an ability's source separately from CardCopyId. AbilitySource is a sealed data class with required, init-only Type and Id properties. Type is AbilitySourceType: CardCopy, Permanent, StackItem, or CommandZoneItem. Id is the selected source's CardCopy.CopyId or object Id. Spell entries leave AbilitySource absent; null means no source identity supplied. These conventions are not validated.

The typed identity may describe a source absent from the current board; it does not promise resolution in the current snapshot. Source history, source characteristics, lookup, and identity changes across zones remain deferred. The four types describe the existing skeleton's identity categories, not a claim that every future source category is covered.

Stack and StackItem are sealed data classes with init-only properties. Validation and behavior are deferred. The model does not push, resolve, or remove entries.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
