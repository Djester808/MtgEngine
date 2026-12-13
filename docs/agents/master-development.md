# Master development coordinator

## Objective and authorization

The user authorized this chat to coordinate ongoing incremental development with multiple agents on 2026-11-03. Continue the established plain-data skeleton scope. Ask questions only when a material ambiguity cannot be resolved from agreed decisions and the code. No gameplay behavior or validation is authorized yet.

## Baseline

Work in C:/Users/John/Documents/Projects/MtgEngine. The sibling mtg-client repository contains preserved non-game app features. Both repositories have extensive uncommitted cleanup deleting the old gameplay implementation. Preserve every pre-existing change. Never reset, restore deleted engine code, or start from a HEAD checkout that omits cleanup. Historical research and retired engine plans are not current requirements. Keep work local and uncommitted; no pushes, deployments, or automatic migration execution.

## Workflow per run

1. Read CLAUDE.md, GLOSSARY.md, relevant docs/*-model.md, and master-development-status.md. Inspect current git state and recent human instructions before choosing work.
2. Select one bounded increment justified by the existing scope or a demonstrated gap in the concrete example. Prefer finishing or correcting existing work to inventing additional architecture. The user defers complex card layouts and special cases.
3. Delegate implementation and independent review to subagents. Give each writer exclusive files and tell reviewers to remain read-only. Agents share this checkout; avoid overlapping edits and do not create cleanup-losing worktrees. Parallelize independent reading/review where useful, not dependent edits.
4. Use installed skills as applicable: domain-modeling for vocabulary, codebase-design for interfaces, implement/TDD for authorized behavior, and code-review for standards and spec review. User instructions supersede generic skill workflows. Skeleton-only work uses build/analyzer checks and the static example, not tautological property tests. Do not commit merely because a generic skill suggests it.
5. Parent inspects the final changes, resolves findings within scope, and runs proportionate verification. Build the Domain project or static example; run the example when reference relationships change. Run broader regression tests when changes affect existing consumers. No claim of live MTGO/Arena parity from static evidence.
6. Update master-development-status.md with actual changes, evidence, next candidate, and any decision needed. Report meaningful completions, failures, or required human input. Remain quiet on unchanged or non-actionable checks.

## Stop conditions

When the agreed skeleton is coherent and no remaining increment is justified without new semantics, report completion of this stage and request the next scope. When a clarification is pending, do independent authorized work only; do not repeat the same question or manufacture work on each wakeup. Never expand into gameplay, validation, APIs, UI, persistence, or speculative fields just to keep agents busy.

## Current example

docs/examples/skeleton-game is a disposable executable static snapshot referencing real Domain classes. It prints full inspection data, not a player-facing view. The example is deliberately incomplete and not a legal Commander deck; Ornithopters demonstrate references and designation only. Card definitions remain external to Game. Commander designation is recorded on Game. The user approved optional typed ability-source identity; source history, lookup, and behavior remain deferred. Consult master-development-status.md for implementation and verification progress.
