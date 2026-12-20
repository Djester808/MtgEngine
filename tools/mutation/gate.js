#!/usr/bin/env node
//
// The mutation gate: Stryker.NET on the lines this change adds or edits, and a verdict.
//
//   node tools/mutation/gate.js [--base origin/master] [--out .mutation-gate]
//
// CI runs it on every pull request (.github/workflows/mutation.yml); you may run the same
// command before you push (after `dotnet tool restore`). It writes <out>/summary.md (the PR
// comment) and exits 1 when the gate fails. For a quicker local run, use the plan:
//
//   node tools/mutation/gate.js --plan [--base origin/master] [--filter "<test-case filter>"]
//
// --plan runs nothing. It prints the spans CI will mutate, writes CI's config for each project
// to <out>/<project>.config.json with a `test-case-filter` (by default the test classes that
// name a changed type), and prints the command that runs it. Then
//
//   node tools/mutation/gate.js --score [--out .mutation-gate]
//
// scores the plan's reports with CI's arithmetic. A test outside the filter can kill a mutant
// in CI, so a local score is never above CI's.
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

/** Stryker.NET `mutate` entries for one project's changed files, read from `projectDir`. */
function mutateSpans(projectDir, files) {
  return Object.entries(files).flatMap(([file, ranges]) => {
    const text = fs.readFileSync(path.join(projectDir, file), 'utf8');
    return characterSpans(text, ranges).map(([a, b]) => `**/${file}{${a}..${b}}`);
  });
}

/**
 * A VSTest filter for the test classes that concern the changed files: every `...Tests` class
 * declared in a test file that names a changed type (the file's name without `.cs`) as a whole
 * word. Helper classes (fakes, handlers) hold no tests and stay out of the filter.
 * Returns null when no test file does, so the run falls back to every test.
 */
function testCaseFilter(changedFiles, testFiles) {
  const types = [...new Set(Object.keys(changedFiles).map((f) => path.posix.basename(f, '.cs')))];
  const mentions = types.map((t) => new RegExp(`\\b${t}\\b`));
  const classes = new Set();
  for (const text of testFiles) {
    if (!mentions.some((m) => m.test(text))) continue;
    for (const match of text.matchAll(/\bclass\s+(\w+Tests)\b/g)) classes.add(match[1]);
  }
  if (classes.size === 0) return null;
  return [...classes]
    .sort()
    .map((c) => `FullyQualifiedName~.${c}.`)
    .join('|');
}

/** Every .cs file of the test project, outside bin and obj. */
function readTestFiles(dir = TEST_PROJECT) {
  return fs.readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory())
      return entry.name === 'bin' || entry.name === 'obj' ? [] : readTestFiles(full);
    return entry.name.endsWith('.cs') ? [fs.readFileSync(full, 'utf8')] : [];
  });
}

/**
 * The Stryker.NET config of one project's run. The gate and the plan both build it here, so a
 * local run is CI's run. `filter` limits the tests; CI leaves it out and runs them all.
 */
function strykerConfig({ base, project, mutate, filter }) {
  return {
    ...base,
    project: `${project}.csproj`,
    mutate,
    concurrency,
    reporters: ['progress', 'json'],
    ...(filter ? { 'test-case-filter': filter } : {}),
  };
}

/** Writes the config of one project's run into `out`. Returns its path and output folder. */
function writeConfig(project, files, filter) {
  const base = JSON.parse(fs.readFileSync(path.join(TEST_PROJECT, 'stryker-config.json'), 'utf8'))[
    'stryker-config'
  ];
  const mutate = mutateSpans(path.join(ROOT, project), files);
  const configFile = path.join(out, `${project}.config.json`);
  const config = strykerConfig({ base, project, mutate, filter });
  fs.writeFileSync(configFile, JSON.stringify({ 'stryker-config': config }, null, 2));
  return { configFile, output: path.join(out, project) };
}

const reportOf = (output) => path.join(output, 'reports', 'mutation-report.json');

/** One Stryker.NET run over one project. Returns 'ok', 'timeout' or 'failed', and the report. */
function runStryker(project, files) {
  const { configFile, output } = writeConfig(project, files);
  const remaining = deadline - Date.now();
  if (remaining <= 0) return { runner: 'timeout' };
  const run = spawnSync('dotnet', ['stryker', '--config-file', configFile, '--output', output], {
    cwd: TEST_PROJECT,
    stdio: 'inherit',
    timeout: remaining,
    killSignal: 'SIGKILL',
  });
  if (run.error?.code === 'ETIMEDOUT') return { runner: 'timeout' };
  const reportFile = reportOf(output);
  if (run.status !== 0 || !fs.existsSync(reportFile)) return { runner: 'failed' };
  return { runner: 'ok', report: JSON.parse(fs.readFileSync(reportFile, 'utf8')) };
}

/** `file` relative to `from` when it sits inside the repository, else absolute; `/` separators. */
function shown(file, from) {
  const inside = !path.relative(ROOT, file).startsWith('..');
  return (inside ? path.relative(from, file) : file).split(path.sep).join('/');
}

/** The command that runs one project's config, from the repository root. */
function strykerCommand(configFile, output) {
  return (
    `cd ${shown(TEST_PROJECT, ROOT)} && dotnet stryker ` +
    `--config-file ${shown(configFile, TEST_PROJECT)} --output ${shown(output, TEST_PROJECT)}`
  );
}

const readSource = (file) => {
  const full = path.join(ROOT, file);
  return fs.existsSync(full) ? fs.readFileSync(full, 'utf8') : null;
};

function freshOut() {
  fs.rmSync(out, { recursive: true, force: true });
  fs.mkdirSync(out, { recursive: true });
}

function changedSource() {
  return changedLines({
    base: opt('base', 'origin/master'),
    include: SOURCE,
    exclude: NOT_SOURCE,
    cwd: ROOT,
  });
}

/** --plan: the spans CI mutates, CI's config per project with a test filter, and the commands. */
function plan() {
  freshOut();
  const changed = changedSource();
  fs.writeFileSync(path.join(out, 'changed-lines.json'), JSON.stringify(changed, null, 2));
  console.log(
    `mutation plan: ${changed.lineCount} changed source line(s) against ${changed.base.slice(0, 7)}`,
  );
  if (changed.lineCount === 0) {
    console.log('Nothing to mutate. CI reports "No changed source lines to mutate."');
    return 0;
  }
  if (changed.lineCount > maxLines)
    console.log(
      `\nCI refuses this change: ${changed.lineCount} lines is over MUTATION_MAX_LINES (${maxLines}). ` +
        'Split the pull request, or raise the cap in the workflow and say why.',
    );
  const filter = opt('filter') ?? testCaseFilter(changed.files, readTestFiles());
  console.log(
    `\nTest filter: ${filter ?? '(none: no test file names a changed type; every test runs)'}`,
  );
  const commands = [];
  for (const [project, files] of Object.entries(byProject(changed.files))) {
    const { configFile, output } = writeConfig(project, files, filter);
    const { mutate } = JSON.parse(fs.readFileSync(configFile, 'utf8'))['stryker-config'];
    console.log(`\nSpans CI mutates in ${project}:`);
    for (const span of mutate) console.log(`  ${span}`);
    console.log(`Config: ${configFile}`);
    commands.push(strykerCommand(configFile, output));
  }
  console.log(`\nRun from ${ROOT}, one at a time:`);
  for (const command of commands) console.log(`  ${command}`);
  console.log(`Then:\n  node tools/mutation/gate.js --score${outArg()}`);
  return 0;
}

/** --score: the gate's verdict over the plan's reports, one per project. */
function score() {
  const changedFile = path.join(out, 'changed-lines.json');
  if (!fs.existsSync(changedFile)) {
    console.log(`No plan in ${out}. Run --plan, then the commands it prints.`);
    return 1;
  }
  const changed = JSON.parse(fs.readFileSync(changedFile, 'utf8'));
  const reports = [];
  for (const project of Object.keys(byProject(changed.files))) {
    const reportFile = reportOf(path.join(out, project));
    if (!fs.existsSync(reportFile)) {
      console.log(`No report for ${project} yet (${reportFile}). Run its command from --plan.`);
      return 1;
    }
    reports.push(JSON.parse(fs.readFileSync(reportFile, 'utf8')));
  }
  const result = evaluate({
    changed,
    reports,
    threshold,
    maxLines,
    timeoutMinutes,
    runner: 'ok',
    readSource,
  });
  console.log(result.markdown);
  return result.pass ? 0 : 1;
}

const outArg = () => (opt('out') ? ` --out ${opt('out')}` : '');

function gate() {
  freshOut();
  const changed = changedSource();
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
  return result.pass ? 0 : 1;
}

if (require.main === module) {
  const mode = args.includes('--plan') ? plan : args.includes('--score') ? score : gate;
  process.exit(mode());
}
module.exports = { characterSpans, byProject, testCaseFilter, strykerConfig };
