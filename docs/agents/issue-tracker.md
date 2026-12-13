# Issue tracker: GitHub

Specs and tickets live in `Djester808/MtgEngine` GitHub Issues. Use `gh` with
`--repo Djester808/MtgEngine` explicitly. Before publishing, verify the repository
with `gh repo view --json nameWithOwner`.

- Read: `gh issue view <number> --repo Djester808/MtgEngine --json number,title,body,labels,comments`.
- List: `gh issue list --repo Djester808/MtgEngine --state open --json number,title,body,labels`.
- Create: `gh issue create --repo Djester808/MtgEngine --title <title> --body-file <file>`.
- Update: `gh issue edit <number> --repo Djester808/MtgEngine --body-file <file>`.
- Comment: `gh issue comment <number> --repo Djester808/MtgEngine --body-file <file>`.
- Labels: use `docs/agents/triage-labels.md` and `gh issue edit --add-label/--remove-label`.
- Close only after recording the outcome and reconciling acceptance criteria.

Write multiline bodies to UTF-8 files and use `--body-file`.
Use native sub-issues and blocking relationships where the installed CLI/API
supports them; inspect command help first. Otherwise record `Part of #N` and
`Blocked by: #N` in the body. A ticket is ready when all blockers are closed.

When a skill says publish to the tracker, create an issue here. When it says fetch
a ticket, read that issue. PRs as a request surface: **no**.

For wayfinding, keep one map issue with linked child issues. Record decisions and
remaining questions in the map; claim a ready child before work and record its
answer before closing it. Publishing audit work does not authorize game deployment
or pushing repository commits.
