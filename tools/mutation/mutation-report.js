// Turns Stryker's JSON report(s) into the mutation gate's verdict and its PR comment.
//
// Kept identical in MtgEngine and mtg-client (tools/mutation/). Stryker.NET and StrykerJS
// both write the mutation-testing-elements schema, so one reader serves both.
//
// The score counts only mutants that start on a line the change added or edited:
//   score = (Killed + Timeout) / (Killed + Timeout + Survived + NoCoverage)
// CompileError and RuntimeError mutants are not counted (no test could have seen them).
// An Ignored mutant is not counted either, and is listed with its reason, because an ignore is
// a claim a reviewer has to agree with: a `Stryker disable` comment in the change must give
// one, after a colon. Stryker's own filters (STRYKER_FILTER) are bookkeeping, not ignores.

const { inRanges } = require('./changed-lines');

const MARKER = '<!-- mutation-gate -->';
const DETECTED = new Set(['Killed', 'Timeout']);
const UNDETECTED = new Set(['Survived', 'NoCoverage']);
const LIST_LIMIT = 50;
// Stryker.NET's own bookkeeping, not a reviewer's claim: a mutant outside the span, and a block
// removal it skips because the statements inside the block are mutated already.
const STRYKER_FILTER = /mutate filter|block already covered filter/i;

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
function collectMutants(reports, changedFiles) {
  const changedPaths = Object.keys(changedFiles);
  const byKey = new Map();
  for (const report of reports) {
    for (const [reportPath, file] of Object.entries(report.files ?? {})) {
      const path = matchChanged(reportPath, changedPaths);
      if (!path) continue;
      const lines = (file.source ?? '').split(/\r?\n/);
      for (const m of file.mutants ?? []) {
        if (m.status === 'Ignored' && STRYKER_FILTER.test(m.statusReason ?? '')) continue;
        const line = m.location.start.line;
        if (!inRanges(changedFiles[path], line)) continue;
        const { start, end } = m.location;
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
        if (previous && DETECTED.has(previous.status)) continue;
        byKey.set(key, {
          path,
          line,
          endLine: end.line,
          mutator: m.mutatorName,
          replacement: m.replacement ?? '',
          original: (lines[line - 1] ?? '').trim(),
          status: m.status,
          reason: m.statusReason ?? '',
        });
      }
    }
  }
  return [...byKey.values()].sort((a, b) => a.path.localeCompare(b.path) || a.line - b.line);
}

/** `Stryker disable` comments on changed lines that give no reason after a colon. */
function unreasonedDisables(changedFiles, readSource) {
  const found = [];
  for (const [path, ranges] of Object.entries(changedFiles)) {
    const text = readSource(path);
    if (text == null) continue;
    text.split(/\r?\n/).forEach((content, i) => {
      const disable = /Stryker\s+disable\b(.*)$/i.exec(content);
      if (disable && inRanges(ranges, i + 1) && !/:\s*\S/.test(disable[1])) {
        found.push({ path, line: i + 1, original: content.trim() });
      }
    });
  }
  return found;
}

/**
 * The verdict. `runner` is how the Stryker run ended: 'ok', 'none' (no changed source
 * lines, nothing to run), 'too-large', 'timeout' or 'failed'.
 */
function evaluate({ changed, reports, threshold, maxLines, timeoutMinutes, runner, readSource }) {
  const mutants = runner === 'ok' ? collectMutants(reports, changed.files) : [];
  const count = (set) => mutants.filter((m) => set.has(m.status)).length;
  const detected = count(DETECTED);
  const undetected = count(UNDETECTED);
  const scored = detected + undetected;
  const score = scored === 0 ? null : (100 * detected) / scored;
  const disables = unreasonedDisables(changed.files, readSource);

  const problems = [];
  if (runner === 'too-large') {
    problems.push(
      `The change edits ${changed.lineCount} source lines; the gate runs on at most ${maxLines}. ` +
        'Split the pull request, or raise MUTATION_MAX_LINES in the workflow in this PR and say why.',
    );
  } else if (runner === 'timeout') {
    problems.push(
      `Stryker did not finish inside ${timeoutMinutes} minutes, so nothing was measured. ` +
        'Split the pull request or find the slow test in the job log.',
    );
  } else if (runner === 'failed') {
    problems.push('Stryker failed before it produced a report. The job log has its error.');
  }
  if (score !== null && score < threshold) {
    problems.push(
      `The mutation score of the changed code is ${formatScore(score)}, below the ${threshold}% threshold. ` +
        'Kill the surviving mutants below with assertions, or mark a mutant no test can kill with a ' +
        '`Stryker disable` comment that gives the reason.',
    );
  }
  for (const d of disables) {
    problems.push(
      `${d.path}:${d.line} has a \`Stryker disable\` comment with no reason after a colon.`,
    );
  }

  const result = {
    pass: problems.length === 0,
    score,
    counts: {
      killed: count(new Set(['Killed'])),
      timeout: count(new Set(['Timeout'])),
      survived: count(new Set(['Survived'])),
      noCoverage: count(new Set(['NoCoverage'])),
      ignored: count(new Set(['Ignored'])),
      notRun: mutants.length - scored - count(new Set(['Ignored'])),
    },
    undetected: mutants.filter((m) => UNDETECTED.has(m.status)),
    ignored: mutants.filter((m) => m.status === 'Ignored'),
    problems,
  };
  result.markdown = toMarkdown(result, { changed, threshold, runner });
  return result;
}

function formatScore(score) {
  return `${Math.floor(score * 100) / 100}%`;
}

/** A code span that cannot break out of itself or the table it sits in. */
function code(text, limit = 80) {
  const flat = String(text).replace(/\s+/g, ' ').replace(/`/g, "'").replace(/\|/g, '\\|');
  return '`' + (flat.length > limit ? flat.slice(0, limit - 1) + '…' : flat) + '`';
}

function toMarkdown(result, { changed, threshold, runner }) {
  const out = [MARKER];
  out.push(`## Mutation gate: ${result.pass ? 'PASS' : 'FAIL'}`, '');
  const fileCount = Object.keys(changed.files).length;
  if (runner === 'none') {
    out.push('No changed source lines to mutate.');
    return out.join('\n') + '\n';
  }
  out.push(
    `Scope: ${changed.lineCount} changed source lines in ${fileCount} file(s), against \`${changed.base.slice(0, 7)}\`.`,
  );
  if (runner === 'ok') {
    const c = result.counts;
    const score =
      result.score === null ? 'n/a (no mutant on the changed lines)' : formatScore(result.score);
    out.push(
      '',
      `**Mutation score: ${score}** (threshold ${threshold}%). ` +
        `${c.killed} killed, ${c.timeout} timed out, ${c.survived} survived, ${c.noCoverage} no coverage; ` +
        `${c.ignored} ignored, ${c.notRun} not compiled or not run.`,
    );
  }
  if (result.problems.length) {
    out.push('', ...result.problems.map((p) => `- ${p}`));
  }
  const table = (title, rows, last) => {
    if (!rows.length) return;
    out.push(
      '',
      `### ${title} (${rows.length})`,
      '',
      `| Where | Mutator | Line | Mutant | ${last[0]} |`,
      '|---|---|---|---|---|',
    );
    for (const m of rows.slice(0, LIST_LIMIT)) {
      out.push(
        `| ${m.path}:${m.line} | ${m.mutator} | ${code(m.original)} | ${code(m.replacement)} | ${last[1](m)} |`,
      );
    }
    if (rows.length > LIST_LIMIT)
      out.push('', `…and ${rows.length - LIST_LIMIT} more in the job's report artifact.`);
  };
  table('Surviving mutants', result.undetected, ['Status', (m) => m.status]);
  table('Ignored mutants (check each reason)', result.ignored, [
    'Reason',
    (m) => code(m.reason, 120),
  ]);
  return out.join('\n') + '\n';
}

/** GitHub annotations that put each surviving mutant on its line in the PR's Files view. */
function annotations(result) {
  return result.undetected.slice(0, LIST_LIMIT).map((m) => {
    const message = `${m.status}: ${m.mutator} -> ${String(m.replacement).replace(/\s+/g, ' ').slice(0, 120)}`;
    return `::warning file=${m.path},line=${m.line},title=Mutant not killed::${message.replace(/%/g, '%25')}`;
  });
}

module.exports = {
  MARKER,
  collectMutants,
  unreasonedDisables,
  evaluate,
  annotations,
  matchChanged,
};
