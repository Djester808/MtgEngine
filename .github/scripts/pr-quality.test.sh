#!/usr/bin/env bash
# Fixture tests for pr-quality.sh.
#
#   bash .github/scripts/pr-quality.test.sh
#
# Each case builds a PR body from leading lines plus a fixture file, runs the check against a
# changed-file fixture, and asserts the exact set of errors: every expected key appears in an
# "::error::" line and there are no other errors. A case that expects no errors also needs exit 0.
# PR_QUALITY_SCRIPT overrides the script under test (used to prove the tests red on old logic).
set -uo pipefail

here=$(cd "$(dirname "$0")" && pwd)
script=${PR_QUALITY_SCRIPT:-$here/pr-quality.sh}
fx=$here/pr-quality-fixtures
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

passed=0
failures=0
unset PR_DRAFT

# check NAME FILES EXPECTED FIXTURE [LINE...]
#   FILES     changed-file fixture (files-*.txt)
#   EXPECTED  ";"-separated error keys, or "" for a passing body
#   FIXTURE   body fixture appended after the LINEs
check() {
  local name=$1 files=$2 expected=$3 fixture=$4
  shift 4
  { [ $# -gt 0 ] && printf '%s\n' "$@" && echo; cat "$fx/$fixture"; } >"$work/body.md"

  local out status
  out=$(bash "$script" "$work/body.md" "$fx/$files" 2>&1)
  status=$?
  local errors
  errors=$(grep -c '::error::' <<<"$out")

  local problems=() keys=() key
  if [ -n "$expected" ]; then IFS=';' read -ra keys <<<"$expected"; fi
  for key in "${keys[@]}"; do
    grep '::error::' <<<"$out" | grep -qiF -- "$key" || problems+=("no error for \"$key\"")
  done
  [ "$errors" -eq "${#keys[@]}" ] || problems+=("expected ${#keys[@]} errors, got $errors")
  local want=0
  [ ${#keys[@]} -eq 0 ] || want=1
  [ "$status" -eq "$want" ] || problems+=("expected exit $want, got $status")

  if [ ${#problems[@]} -eq 0 ]; then
    passed=$((passed + 1))
    echo "ok   $name"
  else
    failures=$((failures + 1))
    echo "FAIL $name: $(IFS=';'; echo "${problems[*]}")"
    sed 's/^/       | /' <<<"$out"
  fi
}

ALL_ROWS='row 1:;row 2:;row 3:;row 4:;row 5:;row 6:;row 7:;row 8:;row 9:;row 10:;row 11:'
MUT='Mutation score (Stryker, changed code): 87.5%'
SKILLS='Skills: ui-design found two tap targets under 44 px; break-ui: no findings'
PLAN='Plan: Djester808/MtgEngine#114'

echo "# passing bodies"
check pass-docs-only                   files-docs.txt        '' table-good.md 'Fixes #12'
check pass-code-with-mutation-score    files-api-code.txt    '' table-good.md 'Fixes #12' "$MUT"
check pass-score-before-keyword        files-api-code.txt    '' table-good.md 'Fixes #12' 'Stryker: 81% of mutants killed'
check pass-mutation-na-with-reason     files-tools-js.txt    '' table-good.md 'Fixes #12' 'Mutation: N/A - only a gate tool changed'
check pass-owner-labels-and-formatting files-docs.txt        '' table-owner-labels.md 'Part of Djester808/MtgEngine#24'
check pass-generated-and-test-files    files-not-code.txt    '' table-good.md 'Fixes #12'
check pass-ui-prototype-url            files-client-ui.txt   '' table-good.md 'Fixes #12' "$MUT" "$SKILLS" 'Prototype and plan: https://github.com/Djester808/MtgEngine/issues/114#issuecomment-1'
check pass-ui-prototype-issue-ref      files-client-ui.txt    '' table-good.md 'Fixes #12' "$MUT" "$SKILLS" "$PLAN" 'Prototype: Djester808/MtgEngine#114'
check pass-styles-only-needs-no-score  files-styles-only.txt '' table-good.md 'Fixes #12' "$SKILLS" "$PLAN" 'Prototype: #114'
check pass-docs-html-is-not-ui        files-docs-html.txt   '' table-good.md 'Fixes #12'
check pass-row-label-escaped-pipe     files-docs.txt        '' table-escaped-pipe-label.md 'Fixes #12'
check pass-comment-opener-inside-fence files-docs.txt       '' table-after-fenced-comment-opener.md 'Fixes #12'
check pass-fence-inside-comment       files-docs.txt        '' table-after-commented-fence.md 'Fixes #12'
check pass-comment-opener-in-inline-code files-docs.txt  '' table-after-inline-code-comment-opener.md 'Fixes #12'

echo "# issue links GitHub accepts"
for link in 'Fix #26' 'Fixes #26' 'Fixed #26' 'fixes: #26' 'Close #26' 'Closes #26' 'Closed #26' \
  'Resolve #26' 'Resolves #26' 'Resolved #26' 'Part of #26' 'Part of Djester808/MtgEngine#26' \
  'Closes Djester808/mtg-client#3' 'Fixes https://github.com/Djester808/MtgEngine/issues/26' \
  '- Resolves #26.' '(fixes #26)'; do
  check "link-accepted: $link" files-docs.txt '' table-good.md "$link"
done

echo "# issue links that do not link"
for link in 'This PR prefixes ids with #3' 'The fix discloses #3' 'Fixes issue 26' 'Part of #' \
  'Fixes the bug in #26' 'Unfixed #26' 'Fixes https://github.com/Djester808/MtgEngine/pull/26' \
  'Fixes #26abc' 'Partof #26'; do
  check "link-rejected: $link" files-docs.txt 'issue link' table-good.md "$link"
done
check link-only-in-comment files-docs.txt 'issue link' table-good.md '<!-- Fixes #26 -->'
check link-only-in-fence   files-docs.txt 'issue link' table-good.md '```' 'Fixes #26' '```'

echo "# quality-bar tables that state nothing"
check fail-keyword-soup         files-client-ui.txt "issue link;$ALL_ROWS;mutation score;prototype;link to the plan;UI skills" keyword-soup.md
check fail-substring-keywords   files-docs.txt      "$ALL_ROWS" keyword-substrings.md 'Fixes #1'
check fail-empty-cells          files-docs.txt      "$ALL_ROWS" table-empty-cells.md 'Fixes #12'
check fail-table-in-comment     files-docs.txt      "$ALL_ROWS" table-in-comment.md 'Fixes #12'
check fail-table-in-fence       files-docs.txt      "$ALL_ROWS" table-in-fence.md 'Fixes #12'
check fail-unclosed-comment     files-docs.txt      "$ALL_ROWS" table-after-unclosed-comment.md
check fail-lone-backtick-is-not-code files-docs.txt      "$ALL_ROWS" table-after-unclosed-backtick.md 'Fixes #12'
check fail-empty-body           files-docs.txt      "issue link;$ALL_ROWS" empty.md
check fail-row7-no-verdict      files-docs.txt      'row 7:'  table-row7-no-verdict.md 'Fixes #12'
check fail-row4-dash-evidence   files-docs.txt      'row 4:'  table-row4-dash-evidence.md 'Fixes #12'
check fail-row9-passed-is-not-a-verdict files-docs.txt 'row 9:' table-row9-passed.md 'Fixes #12'
check fail-row10-cells-swapped  files-docs.txt      'row 10:' table-row10-swapped.md 'Fixes #12'
check fail-row11-missing        files-docs.txt      'row 11:' table-row11-missing.md 'Fixes #12'

echo "# mutation score"
check fail-mutation-negated      files-api-code.txt  'mutation score' table-good.md 'Fixes #12' 'No mutation testing was run.'
check fail-mutation-negated-num  files-api-code.txt  'mutation score' table-good.md 'Fixes #12' 'Not mutation tested; coverage 90%'
check fail-mutation-negated-gap  files-api-code.txt  'mutation score' table-good.md 'Fixes #12' 'We did not run mutation testing; coverage 91%'
check fail-mutation-number-no-percent files-api-code.txt 'mutation score' table-good.md 'Fixes #12' 'Mutation: 12 mutants survived'
check fail-mutation-word-only    files-api-code.txt  'mutation score' table-good.md 'Fixes #12' 'Mutation testing: done'
check fail-mutation-na-no-reason files-api-code.txt  'mutation score' table-good.md 'Fixes #12' 'Mutation score: N/A'
check fail-mutation-score-in-comment files-api-code.txt 'mutation score' table-good.md 'Fixes #12' "<!-- $MUT -->"
check fail-tools-js-is-code      files-tools-js.txt  'mutation score' table-good.md 'Fixes #12'
check fail-component-ts-is-code  files-component-ts.txt 'mutation score' table-good.md 'Fixes #12'

echo "# prototype link"
check fail-prototype-negated        files-client-ui.txt 'prototype' table-good.md 'Fixes #12' "$MUT" "$SKILLS" "$PLAN" 'No prototype.'
check fail-prototype-negated-link   files-client-ui.txt 'prototype' table-good.md 'Fixes #12' "$MUT" "$SKILLS" "$PLAN" 'No prototype was needed, see #114'
check fail-prototype-without-link   files-client-ui.txt 'prototype' table-good.md 'Fixes #12' "$MUT" "$SKILLS" "$PLAN" 'Prototype and plan were posted on the issue.'
check fail-prototype-hash-no-number files-client-ui.txt 'prototype' table-good.md 'Fixes #12' "$MUT" "$SKILLS" "$PLAN" 'Prototype: #TBD'
check fail-link-not-on-prototype-line files-client-ui.txt 'prototype' table-good.md 'Fixes #12' "$MUT" "$SKILLS" 'Prototype: see the issue.' 'Plan: #114'
check pass-component-ts-logic-is-not-ui files-component-ts.txt '' table-good.md 'Fixes #12' "$MUT"
check fail-styles-are-ui            files-styles-only.txt  'prototype' table-good.md 'Fixes #12' "$SKILLS" "$PLAN"
check fail-negated-both             files-client-ui.txt 'mutation score;prototype' table-good.md 'Fixes #1' "$SKILLS" "$PLAN" 'No prototype. No mutation testing was run.'

echo "# product code takes a score, not N/A (MtgEngine#1210)"
for na in 'Mutation: N/A - only a log message changed' 'Mutation score: N/A, no line of src ts changes' \
  'Mutation: N/A, the limit is 80%' 'Stryker: **N/A** here, CI measures it' '**Mutation score**: N/A, coverage 91%'; do
  check "fail-product-na: $na" files-api-code.txt 'mutation score' table-good.md 'Fixes #12' "$na"
done
check fail-client-product-na    files-component-ts.txt 'mutation score' table-good.md 'Fixes #12' 'Mutation: N/A, CI measures it'
check fail-domain-product-na    files-domain-code.txt  'mutation score' table-good.md 'Fixes #12' 'Mutation: N/A, a rename'
check fail-score-line-that-says-na files-api-code.txt  'mutation score' table-good.md 'Fixes #12' 'Mutation: 87% (2 mutants N/A as equivalent)'
# N/A anywhere on a mutation line, beside any other percentage.
for na in 'Mutation score (Stryker, changed code): N/A, the gate is 80%' \
  'Mutation score (changed code): N/A, the gate is 80%' 'Mutation testing is N/A here (limit 80%)'; do
  check "fail-product-na: $na" files-component-ts.txt 'mutation score' table-good.md 'Fixes #12' "$na"
done
check fail-na-beside-a-score    files-api-code.txt 'mutation score' table-good.md 'Fixes #12' "$MUT" 'Stryker job: N/A'
check fail-threshold-is-no-score files-api-code.txt 'mutation score' table-good.md 'Fixes #12' 'Mutation testing: the gate is 80%'
check fail-limit-is-no-score    files-api-code.txt 'mutation score' table-good.md 'Fixes #12' 'Mutation limit: 80%'
check pass-no-mutants           files-api-code.txt '' table-good.md 'Fixes #12' 'Mutation: no mutants, only comments changed'
check pass-data-mutation-in-a-row files-api-code.txt '' table-good.md 'Fixes #12' "$MUT" '| 9 | CQS | N/A | no mutation here |'
check pass-test-helpers-are-not-product files-testing-helper.txt '' table-good.md 'Fixes #12' 'Mutation: N/A, only a test helper changed'

echo "# pending passes on a draft only"
PEND='Mutation: pending, CI measures it when the PR is ready'
check fail-pending-on-ready     files-api-code.txt 'mutation score' table-good.md 'Fixes #12' "$PEND"
PR_DRAFT=false check fail-pending-when-not-draft files-api-code.txt 'mutation score' table-good.md 'Fixes #12' "$PEND"
PR_DRAFT=false check fail-pending-with-limit files-api-code.txt 'mutation score' table-good.md 'Fixes #12' 'Mutation score: pending (limit 80%)'
PR_DRAFT=true check pass-pending-on-draft files-api-code.txt '' table-good.md 'Fixes #12' "$PEND"
PR_DRAFT=true check pass-tools-pending-on-draft files-tools-js.txt '' table-good.md 'Fixes #12' "$PEND"
PR_DRAFT=true check fail-na-on-draft files-api-code.txt 'mutation score' table-good.md 'Fixes #12' 'Mutation: N/A, CI measures it'
PR_DRAFT=true check fail-pending-not-on-mutation-line files-api-code.txt 'mutation score' table-good.md 'Fixes #12' 'CI is pending'

echo "# UI changes name the skills and the plan"
check fail-ui-no-skills         files-styles-only.txt 'UI skills' table-good.md 'Fixes #12' "$PLAN" 'Prototype: #114'
check fail-ui-skills-without-findings files-styles-only.txt 'UI skills' table-good.md 'Fixes #12' "$PLAN" 'Prototype: #114' 'Skills: ui-design, break-ui'
check fail-ui-findings-without-skill files-styles-only.txt 'UI skills' table-good.md 'Fixes #12' "$PLAN" 'Prototype: #114' 'Skills: none ran, no findings'
check fail-ui-skill-in-prose    files-styles-only.txt 'UI skills' table-good.md 'Fixes #12' "$PLAN" 'Prototype: #114' 'The skills ui-design found nothing.'
check pass-ui-skills-list-item  files-styles-only.txt '' table-good.md 'Fixes #12' "$PLAN" 'Prototype: #114' '- **Skills ran**: impeccable found no issue'
check pass-ui-skills-heading    files-styles-only.txt '' table-good.md 'Fixes #12' "$PLAN" 'Prototype: #114' '### Skills: baseline-ui: no findings'
check fail-ui-no-plan           files-styles-only.txt 'link to the plan' table-good.md 'Fixes #12' "$SKILLS" 'Prototype: #114'
check fail-ui-plan-without-link files-styles-only.txt 'link to the plan' table-good.md 'Fixes #12' "$SKILLS" 'Prototype: #114' 'Plan: posted on the issue'
check fail-ui-plan-negated      files-styles-only.txt 'link to the plan' table-good.md 'Fixes #12' "$SKILLS" 'Prototype: #114' 'No plan, see #114'

check fail-ui-skill-not-run     files-styles-only.txt 'UI skills' table-good.md 'Fixes #12' "$PLAN" 'Prototype: #114' 'Skills: ui-design was not run, no findings'
check fail-ui-test-plan-is-no-plan files-styles-only.txt 'link to the plan' table-good.md 'Fixes #12' "$SKILLS" 'Prototype: #114' 'Test plan: see #1'

echo
echo "$passed passed, $failures failed"
[ "$failures" -eq 0 ]
