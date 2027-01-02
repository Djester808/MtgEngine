#!/usr/bin/env node
//
// The mutation gate: Stryker.NET on the lines this change adds or edits, and a verdict.
//
//   node tools/mutation/gate.js [--base origin/master] [--out .mutation-gate]
//
// CI uses --matrix, --shard N and --merge DIR. Merge writes summary.md for
// the PR, full.md for the artifact and exits 1 on failure. With no mode,
// run the shards serially. For a quicker local run use the plan:
//
//   node tools/mutation/gate.js --plan [--base origin/master] [--filter "<test-case filter>"]
//
// --plan runs nothing. It prints the spans CI will mutate, writes CI's config for each project
// to <out>/<project>.config.json with a `test-case-filter` (by default the test classes that
// name a changed type), and prints the command that runs it. Then
//
//   node tools/mutation/gate.js --score [--out .mutation-gate]
//
// scores those reports and prints the rerun commands if necessary. The local
// filter can miss tests that would kill mutants in CI.
//
// This advisory check uses up to three Windows jobs, targeting 85 lines per job.
// Each job starts Stryker once for one project. Build, initial tests, compilation and
// coverage took 15.0–15.4 of its 35 minutes in the trial. CI uses coverage selection throughout.
// For a full-suite check of survivors, run the printed command locally.
//
// Stryker.NET is scoped with `mutate` spans. A span is in characters, not lines:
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
//   MUTATION_MAX_LINES    suggest splitting a larger change (400)
//   MUTATION_TIMEOUT_MIN  budget per shard in minutes (35)
//   MUTATION_CONCURRENCY  Stryker workers (2)

const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const { changedLines, countLines, mergeRanges, inRanges } = require('./changed-lines');
const { evaluate, annotations, collectMutants, matchChanged } = require('./mutation-report');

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
const timeoutMinutes = env('MUTATION_TIMEOUT_MIN', 35);
const concurrency = env('MUTATION_CONCURRENCY', 2);
const out = path.resolve(ROOT, opt('out', '.mutation-gate'));
const BOM = 0xfeff;

function lineStarts(text) {
  const body = text.charCodeAt(0) === BOM ? text.slice(1) : text;
  const starts = [0];
  for (const match of body.matchAll(/\r\n|\n|\r/g)) starts.push(match.index + match[0].length);
  starts.push(body.length);
  return starts;
}

/**
 * Character offsets without the BOM. Keep the final newline as the exclusive
 * bound (CRLF counts as two). With no final newline the bound is EOF itself.
 */
function characterSpans(text, ranges) {
  const starts = lineStarts(text);
  return ranges
    .filter(([first]) => first <= starts.length - 1)
    .map(([first, last]) => {
      const end = starts[Math.min(last, starts.length - 1)];
      const atEof = end === starts.at(-1) && !/[\r\n]$/.test(text);
      return [starts[first - 1], atEof ? end : end - 1];
    });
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

// FilePattern.IsMatch in Stryker.NET 5.2 requires a whole Roslyn node. If a
// shard cuts a hunk, include its tail for crossing nodes but exclude nodes
// wholly in the tail. The merge also enforces ownership by start line.
function shardSpans(files, changed) {
  const spans = [];
  for (const [file, ranges] of Object.entries(files)) {
    const glob = '**/' + file.slice(file.indexOf('/') + 1);
    const text = readSource(file);
    const last = ranges.at(-1)[1];
    const [, end] = changed.files[file].find(([a, b]) => a <= last && last <= b);
    const extended = [...ranges.slice(0, -1), [ranges.at(-1)[0], end]];
    const offsets = characterSpans(text, extended);
    for (const [a, b] of offsets) spans.push(`${glob}{${a}..${b}}`);
    if (end !== last) {
      const [[tail, b]] = characterSpans(text, [[last + 1, end]]);
      spans.push(`!${glob}{${tail}..${b}}`);
    }
  }
  return spans;
}

// Both JSON positions are one-based. Roslyn TextSpan.FromBounds uses an
// exclusive end. Count UTF-16 units in the checkout, including both CR and LF.
function rerunSpans(alive) {
  const offsets = new Map();
  const spans = new Set();
  for (const m of alive) {
    if (!offsets.has(m.path)) offsets.set(m.path, lineStarts(readSource(m.path)));
    const starts = offsets.get(m.path);
    const a = starts[m.line - 1] + m.column - 1;
    const b = starts[m.endLine - 1] + m.endColumn - 1;
    const file = m.path.slice(m.path.indexOf('/') + 1);
    spans.add(`**/${file}{${a}..${b}}`);
  }
  return [...spans];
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
function writeConfig(project, mutate, filter, name = project, rerun = false) {
  const base = JSON.parse(fs.readFileSync(path.join(TEST_PROJECT, 'stryker-config.json'), 'utf8'))[
    'stryker-config'
  ];
  const configFile = path.join(out, `${name}.config.json`);
  const config = strykerConfig({ base, project, mutate, filter });
  if (rerun) config['coverage-analysis'] = 'off';
  fs.writeFileSync(configFile, JSON.stringify({ 'stryker-config': config }, null, 2));
  return { configFile, output: path.join(out, name) };
}

const reportOf = (output) => path.join(output, 'reports', 'mutation-report.json');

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
      `\nOver ${maxLines} lines. Consider whether to split the pull request. CI still measures it.`,
    );
  const filter = opt('filter') ?? testCaseFilter(changed.files, readTestFiles());
  console.log(
    `\nTest filter: ${filter ?? '(none: no test file names a changed type; every test runs)'}`,
  );
  const commands = [];
  for (const project of Object.keys(byProject(changed.files))) {
    const mutate = shardSpans(projectFiles(changed.files, project), changed);
    const { configFile, output } = writeConfig(project, mutate, filter);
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
  const changed = readJson(changedFile);
  const parts = [];
  for (const project of Object.keys(byProject(changed.files))) {
    const reportFile = reportOf(path.join(out, project));
    if (!fs.existsSync(reportFile)) {
      console.log(`No report for ${project} yet (${reportFile}). Run its command from --plan.`);
      return 1;
    }
    const files = projectFiles(changed.files, project);
    const reports = [scoped(readJson(reportFile), files)];
    const alive = collectMutants(reports, files)
      .filter((m) => m.status === 'Survived' || m.status === 'NoCoverage');
    const rerun = reportOf(path.join(out, project + '-rerun'));
    if (fs.existsSync(rerun)) reports.push(scoped(readJson(rerun), files, alive));
    else if (alive.length) {
      const command = survivorCommand(project, alive);
      console.log(`Optional full-suite rerun from ${ROOT}, then --score again:\n  ${command}`);
    }
    parts.push({ files, reports, runner: 'ok' });
  }
  const result = verdict(changed, parts);
  console.log(result.fullMarkdown);
  return result.pass ? 0 : 1;
}

// Manual only. Drop the plan's class filter as well as coverage selection.
function survivorCommand(project, alive, folder = out) {
  const name = project + '-rerun';
  writeConfig(project, rerunSpans(alive), undefined, name, true);
  return strykerCommand(path.join(folder, name + '.config.json'), path.join(folder, name));
}

const outArg = () => (opt('out') ? ` --out ${opt('out')}` : '');

// Walk the sorted, disjoint hunks once. Spread the remainder over the first groups so
// the largest and smallest differ by at most one line, even with a single huge file.
function partition(files, groups) {
  if (!groups) return [];
  const total = countLines(files);
  const parts = Array.from({ length: groups }, () => ({}));
  const size = (i) => Math.floor(total / groups) + Number(i < total % groups);
  let index = 0;
  let left = size(index);
  for (const file of Object.keys(files).sort()) {
    for (const [first, last] of files[file]) {
      let start = first;
      while (start <= last) {
        const end = Math.min(last, start + left - 1);
        (parts[index][file] ||= []).push([start, end]);
        left -= end - start + 1;
        if (!left) left = size(++index);
        start = end + 1;
      }
    }
  }
  return parts;
}

function projectFiles(files, project) {
  return Object.fromEntries(Object.entries(files).filter(([file]) => file.startsWith(project + '/')));
}

// Keep one project per shard. With two touched projects, give the third runner to
// the larger one if it would have split on its own. The 253-line probe put
// 65–79 mutants on each runner. Target that load (ceil(253 / 3) = 85 lines).
function splitShards(files) {
  const projects = Object.keys(byProject(files)).sort();
  if (!projects.length) return [{}];
  const groups = projects.map((project) => projectFiles(files, project));
  const available = 3 - (groups.length - 1); // Reserve one job for each other project.
  const largest = groups.reduce((a, b) => (countLines(a) >= countLines(b) ? a : b));
  return groups.flatMap((group) =>
    partition(
      group,
      group === largest ? Math.min(available, Math.ceil(countLines(group) / 85)) : 1,
    ),
  );
}

function matrix() {
  const changed = changedSource();
  const shards = JSON.stringify(splitShards(changed.files).map((_, i) => i + 1));
  if (process.env.GITHUB_OUTPUT) fs.appendFileSync(process.env.GITHUB_OUTPUT, `shards=${shards}\n`);
  if (process.env.GITHUB_OUTPUT && !changed.lineCount)
    fs.appendFileSync(process.env.GITHUB_OUTPUT, 'empty=true\n');
  console.log(shards);
  return 0;
}

const readJson = (file) => JSON.parse(fs.readFileSync(file, 'utf8'));
const key = (m) =>
  JSON.stringify([m.path, m.mutator, m.replacement, m.line, m.column, m.endLine, m.endColumn]);

// A Stryker report may contain the entire project, including ignored neighbours.
// A rerun can also select nested mutants. Only update the requested identities.
function scoped(report, files, alive) {
  if (!report.files || typeof report.files !== 'object' || Array.isArray(report.files))
    throw new Error('Invalid Stryker JSON report: expected a files object.');
  const wanted = alive && new Set(alive.map(key));
  const result = {};
  for (const [name, file] of Object.entries(report.files)) {
    const source = matchChanged(name, Object.keys(files));
    if (!source) continue;
    const mutants = file.mutants.filter((m) => {
      const { start, end } = m.location;
      if (!inRanges(files[source], start.line)) return false;
      if (!wanted) return true;
      return ['Killed', 'Timeout', 'Survived', 'NoCoverage'].includes(m.status) &&
        wanted.has(key({
          path: source, mutator: m.mutatorName, replacement: m.replacement ?? '',
          line: start.line, column: start.column, endLine: end.line, endColumn: end.column,
        }));
    });
    result[source] = { source: file.source, mutants };
  }
  // Only the initial run must cover every planned file. A survivor rerun targets a subset.
  if (!wanted) {
    for (const file of Object.keys(files)) {
      if (!Object.hasOwn(result, file)) throw new Error(`Missing from Stryker report: ${file}`);
    }
    // Stryker can give up on a mutant ("failed to test N mutant(s)") and still exit 0.
    const mutants = Object.values(result).flatMap((file) => file.mutants);
    const untested = mutants.filter((m) => m.status === 'Pending').length;
    if (untested) throw new Error(`Stryker left ${untested} changed mutant(s) untested.`);
  }
  return { files: result };
}

/**
 * Start Stryker once, then read its report whatever the exit code says (MtgEngine#330). It writes
 * the JSON once, after the last mutant, so a report that parses, lists every planned file and
 * leaves no changed mutant untested is a finished run, and the score decides. Without such a
 * report the shard is not measured and fails.
 */
function runShard(files, changed, id) {
  const [project] = Object.keys(byProject(files));
  const part = { base: changed.base, files, runner: 'ok' };
  if (!project) return part;

  const start = Date.now();
  const label = `Stryker shard ${id} (${project}, ${countLines(files)} lines)`;
  console.log(`${label} starting, budget ${timeoutMinutes} min`);
  part.runner = 'failed';
  try {
    const { configFile, output } = writeConfig(project, shardSpans(files, changed), undefined, String(id));
    const remaining = start + timeoutMinutes * 60_000 - Date.now();
    if (remaining <= 0) {
      part.runner = 'timeout';
      return part;
    }
    const run = spawnSync('dotnet', ['stryker', '--config-file', configFile, '--output', output], {
      cwd: TEST_PROJECT,
      stdio: 'inherit',
      timeout: remaining,
      killSignal: 'SIGKILL',
    });
    // spawnSync has waited for exit or killed the child. The fresh output folder
    // may already hold the final JSON. A truncated write must still fail.
    if (run.error?.code === 'ETIMEDOUT') part.runner = 'timeout';
    const exit = `Stryker ended with ${run.error?.code ?? run.status ?? run.signal}`;
    // The merge repeats this on the pull request.
    if (run.status !== 0) part.exit = `${label}: ${exit}.`;
    if (!fs.existsSync(reportOf(output))) {
      console.error(`${exit} and wrote no report.`);
      return part;
    }
    part.report = scoped(readJson(reportOf(output)), files);
    part.runner = 'ok';
    if (part.exit) {
      const note = `${label}: ${exit} after it wrote a complete report. The score comes from it.`;
      console.log(process.env.GITHUB_ACTIONS ? `::warning title=Stryker did not end cleanly::${note}` : note);
    }
  } catch (error) {
    console.error(error);
  } finally {
    const minutes = ((Date.now() - start) / 60_000).toFixed(1);
    console.log(`${label} finished in ${minutes} min (${part.runner})`);
  }
  return part;
}

function shard() {
  freshOut();
  const changed = changedSource();
  const id = Number(opt('shard'));
  const files = splitShards(changed.files)[id - 1];
  if (!files) throw new Error(`Invalid shard ${id}`);
  const part = runShard(files, changed, id);
  fs.writeFileSync(path.join(out, 'result.json'), JSON.stringify(part));
  return part.runner === 'ok' ? 0 : 1;
}

function readPart(folder, id) {
  const file = path.join(folder, 'mutation-shard-' + id, 'result.json');
  return fs.existsSync(file) ? readJson(file) : null;
}

function measure(part, files, changed) {
  if (part?.base !== changed.base || JSON.stringify(part.files) !== JSON.stringify(files))
    part = null;
  const exit = part?.exit;
  if (part?.runner === 'ok' && part.report)
    return { files, reports: [scoped(part.report, files)], runner: 'ok', exit };
  return { files, reports: [], runner: part?.runner === 'timeout' ? 'timeout' : 'failed', exit };
}

function verdict(changed, parts) {
  // A missing stretch can cross several job boundaries. Merge only within each file.
  const remainder = {};
  for (const part of parts) {
    if (part.runner === 'ok') continue;
    for (const [file, ranges] of Object.entries(part.files)) (remainder[file] ||= []).push(...ranges);
  }
  const missing = Object.entries(remainder).flatMap(([file, ranges]) =>
    mergeRanges(ranges).map(([a, b]) => `${file}:${a}-${b}`),
  );
  let runner = changed.lineCount ? 'ok' : 'none';
  if (parts.some((p) => p.runner === 'timeout')) runner = 'timeout';
  else if (
    parts.some((p) => p.runner !== 'ok') ||
    (process.env.SHARD_RESULT && process.env.SHARD_RESULT !== 'success')
  ) runner = 'failed';
  return evaluate({
    changed,
    reports: parts.flatMap((p) => p.reports),
    testedLines: changed.lineCount - countLines(remainder),
    missing,
    threshold,
    maxLines,
    timeoutMinutes,
    runner,
    readSource,
  });
}

function gate() {
  freshOut();
  const changed = changedSource();
  fs.writeFileSync(path.join(out, 'changed-lines.json'), JSON.stringify(changed, null, 2));
  const folder = opt('merge');
  const shards = changed.lineCount ? splitShards(changed.files) : [];
  const parts = shards.map((files, index) => {
    const id = index + 1;
    try {
      const part = folder ? readPart(folder, id) : runShard(files, changed, id);
      return measure(part, files, changed);
    } catch (error) {
      console.error(error);
      return measure(null, files, changed);
    }
  });
  const result = verdict(changed, parts);
  const exits = parts.filter((p) => p.exit).map((p) => `- ${p.exit}\n`);
  if (exits.length) {
    const section = `\n### Stryker exits with an error\n\n${exits.join('')}`;
    result.markdown += section;
    result.fullMarkdown += section;
  }
  if (result.undetected.length) {
    // The merge runs in a temporary directory. Print paths for an extracted artifact.
    if (folder) console.log('Extract mutation-report into .mutation-gate at the repository root.');
    console.log('Optional full-suite survivor rerun from the repository root:');
    const local = folder ? path.join(ROOT, '.mutation-gate') : out;
    for (const project of Object.keys(byProject(changed.files))) {
      const alive = result.undetected.filter((m) => m.path.startsWith(project + '/'));
      if (alive.length) console.log('  ' + survivorCommand(project, alive, local));
    }
  }
  fs.writeFileSync(path.join(out, 'summary.md'), result.markdown);
  fs.writeFileSync(path.join(out, 'full.md'), result.fullMarkdown);
  if (process.env.GITHUB_STEP_SUMMARY)
    fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, result.markdown);
  if (process.env.GITHUB_ACTIONS) annotations(result).forEach((a) => console.log(a));
  console.log('\n' + result.markdown);
  return result.pass ? 0 : 1;
}

if (require.main === module) {
  const modes = { '--plan': plan, '--score': score, '--matrix': matrix, '--shard': shard };
  const mode = modes[args.find((arg) => Object.hasOwn(modes, arg))] || gate;
  process.exit(mode());
}
module.exports = { characterSpans, byProject, testCaseFilter, strykerConfig, splitShards };
