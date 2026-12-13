# Phase skeleton

Phase is a separate descriptive structure with a required Type (PhaseType) and an immutable Steps collection of StepType values in order. It is a sealed data class with init-only properties.

The agreed phase and step vocabulary is:

| Phase type | Steps |
| --- | --- |
| Beginning | Untap, Upkeep, Draw |
| PrecombatMain | None |
| Combat | BeginningOfCombat, DeclareAttackers, DeclareBlockers, CombatDamage, EndOfCombat |
| PostcombatMain | None |
| Ending | End, Cleanup |

This table describes the intended structure; the skeleton neither populates steps automatically nor validates phase/step combinations. Main phases are represented with an empty Steps collection.

Turn references this structure through CurrentPhase and records CurrentStep separately (see turn-model.md). Game connects to it through nullable CurrentTurn. Repetition, transitions, and progression behavior remain deferred.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
