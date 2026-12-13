# Turn skeleton

Turn contains required Number (an integer), ActivePlayerId (referencing Player.Id), and CurrentPhase (the existing Phase structure), plus nullable CurrentStep (StepType). CurrentStep is absent during main phases.

Game.CurrentTurn is nullable: null describes a game before a turn has been established. Turn is a sealed data class with init-only properties, consistent with the other skeletons.

No starting number or phase is assumed. Turn history, priority, extra-turn scheduling, validation, and progression are deferred. The skeleton does not enforce player references, number ranges, or phase/step combinations.

Verification is compilation with repository analyzers and review against these agreed properties. No property-assignment tests are added.
