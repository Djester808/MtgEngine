// Turns Stryker's JSON report(s) into the mutation gate's verdict and its PR comment.
//
// Shared with mtg-client#331: schema reader, scoring, comment checks, summary and annotations.
// Only the ConfigureAwait hook and its helper are API-specific (MtgEngine#348).
// mutation-report.test.js checks the shared text against the pinned client revision.
//
// The score counts only mutants that start on a line the change added or edited:
//   score = (Killed + Timeout) / (Killed + Timeout + Survived + NoCoverage)
// CompileError and RuntimeError mutants are not counted (no test could have seen them).
//
// An excused mutant is not counted either, and is listed with its reason, because an excuse is
// a claim a reviewer has to agree with. There are two ways to make one, and both must give a
// reason after a colon:
//   // mutation-gate equivalent `value <= min`: value == min returns min either way
//     excuses exactly one surviving mutant: the nearest one at or below the comment, within
//     COMMENT_REACH lines, whose replacement is that text. A second identical mutant needs a
//     second comment. Every other mutant on the line is still run and counted.
//   // Stryker disable next-line EqualityOperator: <reason>       (StrykerJS)
//   // Stryker disable once Equality : <reason>                   (Stryker.NET)
//     Stryker's own switch. Neither tool can target one mutant: it turns off every mutant of
//     that mutator on the line, killable ones included. Use it for a line no test can reach.
//     Only these single-line forms are accepted on a changed line, as the directive that opens
//     the comment and the only `Stryker disable` on the line; a plain `Stryker disable` turns
//     mutation off for the rest of the file and fails the gate.
// A change whose every mutant is excused fails too: nothing was measured.
// Stryker's own filters (STRYKER_FILTER) are bookkeeping, not excuses.

const { inRanges } = require('./changed-lines');

const MARKER = '<!-- mutation-gate -->';
const DETECTED = new Set(['Killed', 'Timeout']);
const UNDETECTED = new Set(['Survived', 'NoCoverage']);
const ANNOTATION_LIMIT = 50;
// Leave room under GitHub's 65,536 characters for the workflow's run link.
const SUMMARY_LIMIT = 60000;
// Filtered neighbours and already-covered blocks are bookkeeping. Stryker.NET also
// filters whole nodes that start inside a changed hunk but extend beyond it.
const STRYKER_FILTER = /mutate filter|block already covered filter/i;
// How many lines above a mutant its comment may sit (the mutant's own line included).
const COMMENT_REACH = 3;
// `mutation-gate equivalent \`<replacement>\`: <reason>`
const EQUIVALENT = /mutation-gate\s+equivalent\s+`([^`]*)`\s*(?::\s*(.*))?$/i;
// Any comment that excuses a mutant; the text after it must carry a reason.
const EXCUSE = /(Stryker\s+disable|mutation-gate\s+equivalent)\b(.*)$/i;
// The single-line `Stryker disable` form each tool understands, as the directive that opens the
// comment (Stryker reads only that; the reason after it is free text). Any other form runs to
// the end of the file (or to a `Stryker restore`).
const SINGLE_LINE_FORM = (path) => (/\.cs$/i.test(path) ? 'once' : 'next-line');
const SINGLE_LINE_DISABLE = (path) =>
  new RegExp(`(?:\\/\\/|\\/\\*)\\s*Stryker\\s+disable\\s+${SINGLE_LINE_FORM(path)}\\b`, 'i');
const ANY_DISABLE = /Stryker\s+disable\b/gi;
const squash = (text) => String(text).replace(/\s+/g, ' ').trim();

const toSlash = (p) => p.replace(/\\/g, '/');

/** The changed path a report path refers to (reports may hold absolute paths), or null. */
function matchChanged(reportPath, changedPaths) {
  const p = toSlash(reportPath);
  return changedPaths.find((c) => p === c || p.endsWith('/' + c)) ?? null;
}

/**
 * Every in-scope mutant across `reports`, one entry per mutant. Reports come in run order:
 * a mutant any run detected stays detected; otherwise the later run's status wins, so a
 * second pass with wider coverage can correct the first.
 */
function collectMutants(reports, changedFiles, applyEquivalents = true) {
  const changedPaths = Object.keys(changedFiles);
  const byKey = new Map();
  const sources = {};
  for (const report of reports) {
    for (const [reportPath, file] of Object.entries(report.files ?? {})) {
      const path = matchChanged(reportPath, changedPaths);
      if (!path) continue;
      const lines = (file.source ?? '').split(/\r?\n/);
      sources[path] = lines;
      for (const m of file.mutants ?? []) {
        const { start, end } = m.location;
        const line = start.line;
        const hunk = changedFiles[path].find(([a, b]) => a <= line && line <= b);
        if (!hunk) continue;
        let status = m.status;
        if (status === 'Ignored' && STRYKER_FILTER.test(m.statusReason)) {
          if (!/^Removed by mutate filter\b/i.test(m.statusReason) || end.line <= hunk[1]) continue;
          status = 'Crossing';
        }
        const key = [
          path,
          m.mutatorName,
          m.replacement,
          start.line,
          start.column,
          end.line,
          end.column,
        ].join('|');
        const previous = byKey.get(key);
        if (previous && (DETECTED.has(previous.status) || status === 'Crossing')) continue;
        byKey.set(key, {
          path,
          line,
          column: start.column,
          endColumn: end.column,
          endLine: end.line,
          mutator: m.mutatorName,
          replacement: m.replacement ?? '',
          original: (lines[line - 1] ?? '').trim(),
          status,
          reason: ignoreReason(m, lines),
        });
      }
    }
  }
  const mutants = [...byKey.values()].sort(
    (a, b) => a.path.localeCompare(b.path) || a.line - b.line || a.column - b.column,
  );
  excuseConfigureAwaitFlips(mutants, sources);
  if (applyEquivalents) excuseEquivalents(mutants, sources);
  return mutants;
}

/**
 * `ConfigureAwait(false)` -> `ConfigureAwait(true)` is excused for every file, not by an
 * `ignore-methods` entry: that setting drops every mutant on the whole call chain, including the
 * removal of the awaited statement itself (MtgEngine#348). Only the flipped literal is excused:
 * the mutant must replace `false` with `true`, and the text just before it must be
 * `ConfigureAwait(`. API code runs with no synchronization context, so the flag changes nothing a
 * test can see. Every other mutant on the line still runs and counts.
 */
function excuseConfigureAwaitFlips(mutants, sources) {
  for (const m of mutants) {
    if (!UNDETECTED.has(m.status) || m.endLine !== m.line) continue;
    if (m.mutator !== 'Boolean mutation' || squash(m.replacement) !== 'true') continue;
    const text = (sources[m.path] ?? [])[m.line - 1] ?? '';
    if (!/ConfigureAwait\(\s*$/.test(text.slice(0, m.column - 1))) continue;
    if (!/^false\b/.test(text.slice(m.column - 1))) continue;
    Object.assign(m, {
      status: 'Ignored',
      reason: 'ConfigureAwait(false) to (true): no synchronization context in the API',
    });
  }
}

/**
 * Each `mutation-gate equivalent` comment excuses at most one surviving mutant: the nearest one
 * on its own line or the COMMENT_REACH lines below it whose replacement is the comment's text.
 * A comment with no reason excuses nothing (on a changed line it also fails the gate).
 * `mutants` must be sorted by position, so the first unexcused match is the nearest.
 */
function excuseEquivalents(mutants, sources) {
  for (const [path, lines] of Object.entries(sources)) {
    lines.forEach((text, i) => {
      const marker = EQUIVALENT.exec(text);
      const reason = (marker?.[2] ?? '').trim();
      if (!reason) return;
      const comment = i + 1;
      const target = mutants.find(
        (m) =>
          m.path === path &&
          UNDETECTED.has(m.status) &&
          m.line >= comment &&
          m.line <= comment + COMMENT_REACH &&
          squash(m.replacement) === squash(marker[1]),
      );
      if (target) Object.assign(target, { status: 'Ignored', reason: `equivalent: ${reason}` });
    });
  }
}

/**
 * Why a mutant was ignored. StrykerJS reports a disable comment's own reason; Stryker.NET only
 * says "Ignored via code comment.", so the reason is read from the nearest `Stryker disable`
 * comment above the mutant (a `once` comment sits on the line before its statement).
 */
function ignoreReason(m, lines) {
  const reported = m.statusReason ?? '';
  if (m.status !== 'Ignored' || !/via code comment/i.test(reported)) return reported;
  const first = m.location.start.line;
  for (let i = first - 1; i >= Math.max(0, first - 1 - COMMENT_REACH); i--) {
    const disable = /Stryker\s+disable\b([^:]*:\s*(.*))?/i.exec(lines[i] ?? '');
    if (disable) return disable[2]?.trim() || reported;
  }
  return reported;
}

/** Excusing comments on changed lines that give no reason after a colon. */
function unreasonedDisables(changedFiles, readSource) {
  const found = [];
  for (const [path, ranges] of Object.entries(changedFiles)) {
    const text = readSource(path);
    if (text == null) continue;
    text.split(/\r?\n/).forEach((content, i) => {
      const excuse = EXCUSE.exec(content);
      // The mutant named in backticks may hold a colon of its own (`a ? b : c`).
      const rest = excuse ? excuse[2].replace(/`[^`]*`/, '') : '';
      if (excuse && inRanges(ranges, i + 1) && !/:\s*\S/.test(rest)) {
        found.push({ path, line: i + 1, kind: excuse[1].replace(/\s+/g, ' ') });
      }
    });
  }
  return found;
}

/**
 * Changed lines holding a `Stryker disable` that is not exactly one comment opening with the
 * tool's single-line form. A second `Stryker disable` anywhere on the line (in the reason, say)
 * fails it too, so the allowed form in free text cannot vouch for a wide directive.
 */
function wideDisables(changedFiles, readSource) {
  const found = [];
  for (const [path, ranges] of Object.entries(changedFiles)) {
    const text = readSource(path);
    if (text == null) continue;
    const single = SINGLE_LINE_DISABLE(path);
    text.split(/\r?\n/).forEach((content, i) => {
      const disables = (content.match(ANY_DISABLE) ?? []).length;
      if (disables === 0 || !inRanges(ranges, i + 1)) return;
      if (disables > 1 || !single.test(content)) {
        found.push({ path, line: i + 1, form: SINGLE_LINE_FORM(path) });
      }
    });
  }
  return found;
}

/**
 * Score completed reports even when a later run timed out or failed. The caller supplies
 * the lines fully tested and the missing spans. Only a change with no source lines can
 * skip the check. A mutant left out of a required second pass also fails the check.
 */
function evaluate({
  changed,
  reports,
  threshold,
  maxLines,
  timeoutMinutes,
  runner,
  readSource,
  notRerun = [],
  testedLines = runner === 'ok' ? changed.lineCount : 0,
  missing = [],
}) {
  const mutants = collectMutants(reports, changed.files);
  const count = (set) => mutants.filter((m) => set.has(m.status)).length;
  const detected = count(DETECTED);
  const undetected = count(UNDETECTED);
  const scored = detected + undetected;
  const score = scored === 0 ? null : (100 * detected) / scored;
  const disables = unreasonedDisables(changed.files, readSource);

  const problems = [];
  if (runner === 'timeout') problems.push(`Stryker timeout after ${timeoutMinutes} minutes.`);
  if (runner === 'failed') problems.push('A mutation job failed. See the job log.');
  if (missing.length || testedLines !== changed.lineCount || notRerun.length)
    problems.push(
      score === null
        ? 'The run is incomplete and nothing was measured.'
        : 'The change was partly measured. The gate requires a complete run.',
    );
  if (notRerun.length) {
    const first = notRerun[0];
    problems.push(
      `Pass 2 did not run ${notRerun.length} mutant(s) pass 1 left alive, first ` +
        `${code(`${first.path}:${first.line}:${first.column}`, 200)} ${code(first.replacement)}, so ` +
        'they were never measured with every spec. Its spans selected nothing for them: that is a ' +
        'fault in tools/mutation/gate.js, not in this change.',
    );
  }
  if (score !== null && score < threshold) {
    problems.push(
      `The mutation score of the changed code is ${formatScore(score)}, below the ${threshold}% threshold. ` +
        'Kill the surviving mutants below with assertions. For one that no test can kill because it ' +
        'behaves exactly like the original, put `` // mutation-gate equivalent `<mutant>`: <reason> `` ' +
        'above it; that excuses that mutant only. (`Stryker disable` cannot target one mutant: it ' +
        'turns off every mutant of its mutator on the line, killable ones included.)',
    );
  }
  const excused = count(new Set(['Ignored']));
  if (excused > 0 && excused === mutants.length) {
    problems.push(
      `Every mutant on the changed lines is excused (${excused}), so nothing was measured. ` +
        'Add a test that kills at least one of them, or have a reviewer accept the excuses below ' +
        'and merge over this check.',
    );
  } else if (mutants.length && score === null) {
    problems.push('No known mutant was scored, so nothing was measured.');
  }
  for (const d of disables) {
    problems.push(
      `${code(`${d.path}:${d.line}`, 200)} has a \`${d.kind}\` comment with no reason after a colon.`,
    );
  }
  for (const w of wideDisables(changed.files, readSource)) {
    problems.push(
      `${code(`${w.path}:${w.line}`, 200)} has a \`Stryker disable\` that is not one comment opening with ` +
        `\`Stryker disable ${w.form}\`; Stryker would turn mutation off for the rest of the file.`,
    );
  }

  const result = {
    pass: problems.length === 0,
    testedLines,
    known: mutants.length,
    scored,
    missing,
    score,
    counts: {
      killed: count(new Set(['Killed'])),
      timeout: count(new Set(['Timeout'])),
      survived: count(new Set(['Survived'])),
      noCoverage: count(new Set(['NoCoverage'])),
      ignored: excused,
      notRun: mutants.length - scored - excused,
    },
    undetected: mutants.filter((m) => UNDETECTED.has(m.status)),
    ignored: mutants.filter((m) => m.status === 'Ignored'),
    crossing: mutants.filter((m) => m.status === 'Crossing'),
    problems,
  };
  return { ...result, ...toMarkdown(result, { changed, threshold, runner, maxLines }) };
}

function formatScore(score) {
  return `${Math.floor(score * 100) / 100}%`;
}

/** A code span that cannot break out of itself or the table it sits in. */
function code(text, limit = 80) {
  const flat = String(text).replace(/\s+/g, ' ').replace(/`/g, "'").replace(/\|/g, '\\|');
  return '`' + (flat.length > limit ? flat.slice(0, limit - 1) + '…' : flat) + '`';
}

// Each row includes its newline and, for the first row, its section heading.
function renderReport(header, rows) {
  const fullMarkdown = header + rows.join('');
  let length = fullMarkdown.length;
  if (length <= SUMMARY_LIMIT) return { markdown: fullMarkdown, fullMarkdown };

  let omitted = 0;
  let note;
  do {
    omitted++;
    length -= rows[rows.length - omitted].length;
    note = `\n${omitted} ${omitted === 1 ? 'row' : 'rows'} omitted. See \`full.md\` in the \`mutation-report\` artifact for all rows.\n`;
  } while (length + note.length > SUMMARY_LIMIT);
  return { markdown: fullMarkdown.slice(0, length) + note, fullMarkdown };
}

function toMarkdown(result, { changed, threshold, runner, maxLines }) {
  const out = [MARKER];
  out.push(`## Mutation gate: ${result.pass ? 'PASS' : 'FAIL'}`, '');
  const fileCount = Object.keys(changed.files).length;
  if (runner === 'none') {
    out.push('No changed source lines to mutate.');
    return renderReport(out.join('\n') + '\n', []);
  }
  out.push(
    `Scope: ${changed.lineCount} changed source lines in ${fileCount} file(s), against \`${changed.base.slice(0, 7)}\`.`,
  );
  if (changed.lineCount > maxLines)
    out.push(`Over ${maxLines} lines. Consider whether to split the pull request.`);
  const c = result.counts;
  const unscored = result.pass ? 'n/a (no mutant on the changed lines)' : 'n/a';
  const score = result.score === null ? unscored : formatScore(result.score);
  out.push(
    '',
    `${result.testedLines} of ${changed.lineCount} changed lines tested, ` +
      `${result.scored} of ${result.known} known mutants tested.`,
    '',
    `**Mutation score: ${score}** (threshold ${threshold}%). ` +
      `${c.killed} killed, ${c.timeout} timed out, ${c.survived} survived, ${c.noCoverage} no coverage; ` +
      `${c.ignored} excused, ${c.notRun} not compiled or not run.`,
  );
  const rows = [];
  const section = (heading, items, format) => {
    items.forEach((item, i) => rows.push((i === 0 ? heading : '') + format(item) + '\n'));
  };
  section('\n', result.problems, (problem) => '- ' + problem);
  section('\n### Not measured\n\n', result.missing, (span) => '- ' + code(span, Infinity));
  section('\n### Crossed a change boundary (not run)\n\n', result.crossing, (m) =>
    '- ' + code(`${m.path}:${m.line}-${m.endLine}`, Infinity),
  );
  const table = (title, mutants, last) => {
    section(
      `\n### ${title} (${mutants.length})\n\n` +
        `| Where | Mutator | Line | Mutant | ${last[0]} |\n|---|---|---|---|---|\n`,
      mutants,
      (m) =>
        `| ${code(`${m.path}:${m.line}`, 200)} | ${code(m.mutator)} | ${code(m.original)} | ${code(m.replacement)} | ${last[1](m)} |`,
    );
  };
  table('Surviving mutants', result.undetected, ['Status', (m) => m.status]);
  table('Excused mutants (check each reason)', result.ignored, [
    'Reason',
    (m) => code(m.reason, 120),
  ]);
  return renderReport(out.join('\n') + '\n', rows);
}

/** GitHub annotations that put each surviving mutant on its line in the PR's Files view. */
function annotations(result) {
  return result.undetected.slice(0, ANNOTATION_LIMIT).map((m) => {
    const message = `${m.status}: ${m.mutator} -> ${String(m.replacement).replace(/\s+/g, ' ').slice(0, 120)}`;
    return `::warning file=${m.path},line=${m.line},title=Mutant not killed::${message.replace(/%/g, '%25')}`;
  });
}

module.exports = {
  MARKER,
  collectMutants,
  unreasonedDisables,
  wideDisables,
  evaluate,
  annotations,
  matchChanged,
};
