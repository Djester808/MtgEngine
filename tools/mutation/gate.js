#!/usr/bin/env node
//
// The mutation gate: Stryker.NET on the lines this change adds or edits, and a verdict.
//
//   node tools/mutation/gate.js [--base origin/master] [--out .mutation-gate]
//
// CI runs it on every pull request (.github/workflows/mutation.yml); run the same command
// before you push (after `dotnet tool restore`). It writes <out>/summary.md (the PR comment)
// and exits 1 when the gate fails.
//
// Stryker.NET mutates one project per run, so the gate runs once per source project the
// change touches, each run scoped with `mutate` spans. A span is in characters, not lines:
// `**/Services/X.cs{start..end}` counts from the start of the file, BOM dropped, CRLF as
// two characters. `--since` is not used: it was ignored on this codebase, and a changed test
// file widens it to every mutant those tests cover.
//
// The reviewed ignore (log calls) lives in tests/MtgEngine.Api.Tests/stryker-config.json, which a
// local `dotnet stryker` reads too. `ConfigureAwait` is not there: ignore-methods would hide the
// whole awaited statement. mutation-report.js excuses only its `false` to `true` flip.
//
// Settings (environment, so the workflow states them where a reviewer sees them):
//   MUTATION_THRESHOLD    lowest passing score of the changed code, in percent (80)
//   MUTATION_MAX_LINES    most changed source lines the gate will run on (400)
//   MUTATION_TIMEOUT_MIN  budget for every Stryker run together, in minutes (15)
//   MUTATION_CONCURRENCY  Stryker workers (2)

const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const { changedLines } = require('./changed-lines');
const { evaluate, annotations } = require('./mutation-report');

const ROOT = path.join(__dirname, '..', '..');
const TEST_PROJECT = path.join(ROOT, 'tests', 'MtgEngine.Api.Tests');
const SOURCE = /^MtgEngine\.(Api|Domain)\/.*\.cs$/;
// Migrations and designer files are generated; nothing in them is a decision a test makes.
const NOT_SOURCE = /\/Migrations\/|\.Designer\.cs$|\/(bin|obj)\//;

const args = process.argv.slice(2);
const opt = (name, fallback) => {
  const i = args.indexOf('--' + name);
  return i >= 0 && args[i + 1] ? args[i + 1] : fallback;
};
const env = (name, fallback) => Number(process.env[name] || fallback);

const threshold = env('MUTATION_THRESHOLD', 80);
const maxLines = env('MUTATION_MAX_LINES', 400);
const timeoutMinutes = env('MUTATION_TIMEOUT_MIN', 15);
const concurrency = env('MUTATION_CONCURRENCY', 2);
const out = path.resolve(ROOT, opt('out', '.mutation-gate'));
const deadline = Date.now() + timeoutMinutes * 60_000;
const BOM = 0xfeff;

/**
 * Character spans of whole lines: [[first char of `first`, last char of `last`]], offsets
 * into `text` with any BOM removed. Line terminators count, CRLF as two.
 */
function characterSpans(text, ranges) {
  const body = text.charCodeAt(0) === BOM ? text.slice(1) : text;
  const starts = [0];
  for (const match of body.matchAll(/\r\n|\n|\r/g)) starts.push(match.index + match[0].length);
  starts.push(body.length);
  return ranges
    .filter(([first]) => first <= starts.length - 1)
    .map(([first, last]) => [starts[first - 1], starts[Math.min(last, starts.length - 1)] - 1]);
}

/** The changed files grouped by the project folder they sit in. */
function byProject(files) {
  const projects = {};
  for (const [file, ranges] of Object.entries(files)) {
    const [project, ...rest] = file.split('/');
    (projects[project] ||= {})[rest.join('/')] = ranges;
  }
  return projects;
}

/** One Stryker.NET run over one project. Returns 'ok', 'timeout' or 'failed', and the report. */
function runStryker(project, files) {
  const base = JSON.parse(fs.readFileSync(path.join(TEST_PROJECT, 'stryker-config.json'), 'utf8'))[
    'stryker-config'
  ];
  const mutate = Object.entries(files).flatMap(([file, ranges]) => {
    const text = fs.readFileSync(path.join(ROOT, project, file), 'utf8');
    return characterSpans(text, ranges).map(([a, b]) => `**/${file}{${a}..${b}}`);
  });
  const output = path.join(out, project);
  const configFile = path.join(out, `${project}.config.json`);
  const config = {
    ...base,
    project: `${project}.csproj`,
    mutate,
    concurrency,
    reporters: ['progress', 'json'],
  };
  fs.writeFileSync(configFile, JSON.stringify({ 'stryker-config': config }, null, 2));

  const remaining = deadline - Date.now();
  if (remaining <= 0) return { runner: 'timeout' };
  const run = spawnSync('dotnet', ['stryker', '--config-file', configFile, '--output', output], {
    cwd: TEST_PROJECT,
    stdio: 'inherit',
    timeout: remaining,
    killSignal: 'SIGKILL',
  });
  if (run.error?.code === 'ETIMEDOUT') return { runner: 'timeout' };
  const reportFile = path.join(output, 'reports', 'mutation-report.json');
  if (run.status !== 0 || !fs.existsSync(reportFile)) return { runner: 'failed' };
  return { runner: 'ok', report: JSON.parse(fs.readFileSync(reportFile, 'utf8')) };
}

function main() {
  fs.rmSync(out, { recursive: true, force: true });
  fs.mkdirSync(out, { recursive: true });
  const changed = changedLines({
    base: opt('base', 'origin/master'),
    include: SOURCE,
    exclude: NOT_SOURCE,
    cwd: ROOT,
  });
  fs.writeFileSync(path.join(out, 'changed-lines.json'), JSON.stringify(changed, null, 2));

  const reports = [];
  let runner = 'ok';
  if (changed.lineCount === 0) runner = 'none';
  else if (changed.lineCount > maxLines) runner = 'too-large';
  else {
    for (const [project, files] of Object.entries(byProject(changed.files))) {
      const run = runStryker(project, files);
      runner = run.runner;
      if (runner !== 'ok') break;
      reports.push(run.report);
    }
  }

  const readSource = (file) => {
    const full = path.join(ROOT, file);
    return fs.existsSync(full) ? fs.readFileSync(full, 'utf8') : null;
  };
  const result = evaluate({
    changed,
    reports,
    threshold,
    maxLines,
    timeoutMinutes,
    runner,
    readSource,
  });
  fs.writeFileSync(path.join(out, 'summary.md'), result.markdown);
  if (process.env.GITHUB_STEP_SUMMARY)
    fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, result.markdown);
  if (process.env.GITHUB_ACTIONS) annotations(result).forEach((a) => console.log(a));
  console.log('\n' + result.markdown);
  process.exit(result.pass ? 0 : 1);
}

if (require.main === module) main();
module.exports = { characterSpans, byProject };
