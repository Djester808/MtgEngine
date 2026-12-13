#!/usr/bin/env bash
# Required check "quality-bar": does a PR body state the owner's quality bar?
#
#   pr-quality.sh BODY_FILE FILES_FILE
#
# BODY_FILE is the PR body as Markdown. FILES_FILE lists the changed paths, one per line.
# Prints one "::error::" line per missing item and exits 1, or exits 0 when every item is there.
# The same file lives in Djester808/MtgEngine and Djester808/mtg-client; keep the two identical.
#
# What is checked, after removing what GitHub does not render (<!-- --> comments, fenced code):
#   1. An issue link: a closing keyword (fix, fixes, fixed, close, closes, closed, resolve,
#      resolves, resolved) or "Part of", then #N, owner/repo#N or an issues URL.
#   2. Quality-bar rows 1 to 11, found by the number in the first cell:
#      | N | <any label> | PASS, FAIL or N/A | <evidence> |
#   3. Code changed -> a mutation line: "mutation" or "Stryker" and a score such as 87% on one
#      line, or "N/A" after the keyword followed by a reason.
#      Code is .cs/.ts/.js/.mjs/.cjs, except EF migrations, *.Designer.cs, *.d.ts, spec and test
#      files, test projects and folders, e2e/, .github/ and *.conf.js / *.config.* files.
#   4. UI changed -> a prototype line with a link (a URL, #N or owner/repo#N).
#      UI is src/**/*.html|scss|css. A *.component.ts change alone is logic, not UI.
#   A line that negates its keyword ("No prototype", "not mutation tested") never counts.
set -euo pipefail
export LC_ALL=C

if [ $# -ne 2 ]; then
  echo "usage: $0 BODY_FILE FILES_FILE" >&2
  exit 2
fi

body=$(tr -d '\r' <"$1")
files=$(tr -d '\r' <"$2")
failed=0

missing() {
  echo "::error::PR body is missing $1"
  failed=1
}

# Remove what GitHub does not render as text: fenced code blocks and HTML comments, in one pass,
# so a "<!--" inside a fence stays code and a fence inside a comment stays hidden.
# An unclosed comment hides the rest of the body; an unclosed fence shows the rest as code.
strip_hidden() {
  local line kept fenced=0 commented=0 fence='^ {0,3}(```|~~~)'
  while IFS= read -r line || [ -n "$line" ]; do
    if [ "$fenced" -eq 1 ]; then
      if [[ $line =~ $fence ]]; then fenced=0; fi
      continue
    fi
    kept=''
    while :; do
      if [ "$commented" -eq 1 ]; then
        if [[ $line != *'-->'* ]]; then break; fi
        line=${line#*'-->'}
        commented=0
      elif [[ $line == *'<!--'* ]]; then
        kept+=${line%%'<!--'*}
        line=${line#*'<!--'}
        commented=1
      else
        kept+=$line
        break
      fi
    done
    if [ "$commented" -eq 0 ] && [[ $kept =~ $fence ]]; then
      fenced=1
    elif [ "$commented" -eq 0 ] || [ -n "$kept" ]; then
      printf '%s\n' "$kept"
    fi
  done <<<"$1"
}

text=$(strip_hidden "$body")
text=${text//'\|'/ } # an escaped pipe is cell text, not a column break

has() { grep -qiE "$1" <<<"$text"; }

# A keyword is negated when "no", "not", "never" or "without" comes up to two words before it.
negated() { echo "(^|[^[:alnum:]])(no|not|never|without)[[:space:]]+([[:alnum:]-]+[[:space:]]+){0,2}($1)"; }

# 1. Issue link
keyword='(fix|fixes|fixed|close|closes|closed|resolve|resolves|resolved|part[[:space:]]+of)'
ref='(#[0-9]+|[[:alnum:]_.-]+/[[:alnum:]_.-]+#[0-9]+|https://github\.com/[[:alnum:]_.-]+/[[:alnum:]_.-]+/issues/[0-9]+)'
if ! has "(^|[^[:alnum:]_])${keyword}:?[[:space:]]+${ref}([^[:alnum:]_]|$)"; then
  missing "an issue link: Fixes #N, Closes owner/repo#N, Part of owner/repo#N or an issues URL"
fi

# 2. Quality-bar rows
number='^[[:space:]]*\|?[[:space:]]*[*_]*([0-9]+)'
verdict='[*_`]*(pass|fail|n/a)[*_`]*'
row="${number}\.?[*_]*[[:space:]]*\|[^|]*\|[[:space:]]*${verdict}([^[:alnum:]/|][^|]*)?\|[^|]*[[:alnum:]]"
complete=$'\n'$(grep -iE "$row" <<<"$text" | sed -E "s/${number}.*/\\1/" || true)$'\n'
for n in 1 2 3 4 5 6 7 8 9 10 11; do
  if [[ $complete != *$'\n'"$n"$'\n'* ]]; then
    missing "quality-bar row ${n}: | ${n} | <label> | PASS, FAIL or N/A | <evidence> |"
  fi
done

# Lines that carry a keyword and do not negate it.
lines_with() { grep -iE "$1" <<<"$text" | grep -viE "$(negated "$1")" || true; }

# 3. Mutation score when code changed
not_code='(^|/)Migrations/|\.Designer\.cs$|\.d\.ts$|\.(spec|test)\.[cm]?[jt]s$|(^|/)(tests?|e2e|\.github)/|(^|/)[^/]*\.Tests/|(^|/)[^/]*\.(conf|config)\.[cm]?[jt]s$'
code=$(grep -E '\.(cs|ts|js|mjs|cjs)$' <<<"$files" | grep -vE "$not_code" || true)
if [ -n "$code" ]; then
  score='[0-9]+(\.[0-9]+)?[[:space:]]*%|(mutation|stryker)[^|]*(^|[^[:alnum:]])n/a[^[:alnum:]]+[[:alpha:]]{2,}'
  if ! grep -qiE "$score" <<<"$(lines_with 'mutation|stryker')"; then
    missing "the mutation score of the changed code: a line with \"mutation\" or \"Stryker\" and NN%, or N/A and a reason"
  fi
fi

# 4. Prototype link when UI changed
ui=$(grep -E '^src/.*\.(html|scss|css)$' <<<"$files" || true)
if [ -n "$ui" ]; then
  link='https?://[^[:space:]]+|(^|[^[:alnum:]_])([[:alnum:]_.-]+/[[:alnum:]_.-]+)?#[0-9]+'
  if ! grep -qiE "$link" <<<"$(lines_with 'prototype')"; then
    missing "a prototype link (UI files changed): a line with \"prototype\" and a URL or #N"
  fi
fi

if [ "$failed" -eq 0 ]; then echo "quality-bar: all items present"; fi
exit "$failed"
