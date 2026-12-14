Comments open with `<!--` and close with `-->`. A double span: ``a `<!--` b``.
A longer run inside a span: `a``` <!-- `.
## Quality bar

| # | Point | Verdict | Evidence |
|---|---|---|---|
| 1 | Full test | PASS | API suite 812/812, client suite 1374/1374, production build OK |
| 2 | SOLID | PASS | The new service has one job and is reached through its interface |
| 3 | ACID | N/A | No writes |
| 4 | Abstract and extend | PASS | Reuses the shared grid |
| 5 | No dead code | PASS | grep finds no readers of the removed field |
| 6 | Lint/format | PASS | dotnet format and ng lint clean |
| 7 | UI best practice | N/A | No UI change |
| 8 | DRY / KISS / YAGNI | PASS | One small adapter |
| 9 | Idempotency / CQS | PASS | Reads change nothing |
| 10 | Safety | PASS | Fixed ProblemDetails text |
| 11 | 12-factor config | PASS | No config touched |
