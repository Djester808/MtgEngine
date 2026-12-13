# Descriptive card model

## Agreed scope

The first slice defines a plain card data model with a stable definition identifier and separate, ordered faces. Each face holds its own name, mana cost, colors, color indicator, supertypes, card types, subtypes, rules text, power, toughness, loyalty, and defense.

The model stores current official characteristics. Rules text and mana symbols remain text; characteristic values preserve expressions such as `*` and `1+*`. An absent mana cost is distinct from `{0}`. An absent power, toughness, loyalty, or defense is distinct from zero. Empty colors mean colorless, and an empty color indicator means no indicator.

## Design

The card and face are sealed data classes with init-only properties and immutable collections. Type names are strings so descriptive data does not depend on the existing catalog's closed card-type flags. Card colors contain the five colors; colorlessness is represented by an empty collection.

The identifier and faces must be supplied when constructing a card, and each face must have its name supplied. These are construction requirements, not runtime validation: this slice does not enforce nonempty identifiers, nonempty face lists, or valid source data.

Card definitions are shared outside Game. CardCopy.CardId identifies the shared Card.Id; each Game holds its own card copies rather than a CardDefinitions collection. Definition lookup behavior and storage remain deferred, with no new catalog, service, or container model introduced.

The existing catalog model continues serving collection and deck features. Mapping catalog data into this new model is future work. Printing metadata, game state, ability execution, subclasses, layout-specific rules, and specialized hand/life modifiers are outside this slice.

## Verification

Review the data shape against the agreed fields, compile with repository analyzers, and run existing regression tests. There is no new behavior to test; property-assignment tests would merely repeat the declarations. The previously discussed HTTP testing seam is deferred until a feature exposes behavior through HTTP.

## Evidence

The repository's official Comprehensive Rules reference, rules 108.1 and 109.3, supplies the Oracle wording and characteristics vocabulary. This model makes no claim of live MTGO or Arena parity.
