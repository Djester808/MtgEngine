//   node --test tools/mutation/gate.test.js

const { test } = require('node:test');
const assert = require('node:assert/strict');
const { execFileSync, spawnSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
// Requiring the gate must not run a mode. If it did, the mode's process.exit would end this file
// with 0 before any test ran, and node --test would report the file green.
const realExit = process.exit;
process.exit = (code) => {
  throw new Error(`gate.js ran a mode when it was required (exit ${code})`);
};
const {
  characterSpans, byProject, testCaseFilter, strykerConfig, splitShards, batches,
} = require('./gate');
process.exit = realExit;

/** The text a span selects, the way Stryker.NET reads the file: BOM dropped. */
const BOM = String.fromCharCode(0xfeff);
const select = (text, [start, end]) =>
  (text.startsWith(BOM) ? text.slice(1) : text).slice(start, end + 1);

test('a span runs from the first character of its first line to the end of its last, CRLF as two', () => {
  const text = BOM + 'using X;\r\nclass A\r\n{\r\n    int B() => 1;\r\n}\r\n';
  const spans = characterSpans(text, [
    [2, 2],
    [4, 5],
  ]);
  assert.deepEqual(spans, [
    [10, 18],
    [22, 43],
  ]);
  assert.equal(select(text, spans[0]), 'class A\r\n');
  assert.equal(select(text, spans[1]), '    int B() => 1;\r\n}\r\n');
});

test('a last line with no line ending ends at the last character', () => {
  const text = 'a\nbb';
  const spans = characterSpans(text, [[2, 2]]);
  assert.equal(select(text, spans[0]), 'bb');
});

test('groups changed files by project folder, keeping the path inside the project', () => {
  assert.deepEqual(
    byProject({
      'MtgEngine.Api/Services/A.cs': [[1, 2]],
      'MtgEngine.Api/B.cs': [[3, 3]],
      'MtgEngine.Domain/Models/C.cs': [[4, 4]],
    }),
    {
      'MtgEngine.Api': { 'Services/A.cs': [[1, 2]], 'B.cs': [[3, 3]] },
      'MtgEngine.Domain': { 'Models/C.cs': [[4, 4]] },
    },
  );
});

test('filters the tests to each Tests class in a test file that names a changed type as a whole word', () => {
  const files = {
    'MtgEngine.Api/Services/DeckService.cs': [[1, 1]],
    'MtgEngine.Domain/Models/Card.cs': [[1, 1]],
  };
  const tests = [
    'public class DeckServiceTests { DeckService s; }\npublic class DeckHelpers { }',
    'public sealed class CardTests { Card c; }',
    // Names only a longer type that starts with a changed one: not a match.
    'public class CardPriceTests { CardPrice p; DeckServiceFactory f; }',
  ];
  assert.equal(
    testCaseFilter(files, tests),
    'FullyQualifiedName~.CardTests.|FullyQualifiedName~.DeckServiceTests.',
  );
});

test('runs every test when no test file names a changed type', () => {
  assert.equal(testCaseFilter({ 'MtgEngine.Api/A.cs': [[1, 1]] }, ['class BTests { }']), null);
});

test('the config carries the spans, two workers, a JSON report and the filter only when given', () => {
  const base = { 'ignore-methods': ['Log*'], concurrency: 4 };
  const filtered = strykerConfig({
    base,
    project: 'MtgEngine.Api',
    mutate: ['**/A.cs{0..9}'],
    filter: 'FullyQualifiedName~.ATests.',
  });
  assert.deepEqual(filtered, {
    'ignore-methods': ['Log*'],
    project: 'MtgEngine.Api.csproj',
    mutate: ['**/A.cs{0..9}'],
    concurrency: 2,
    reporters: ['progress', 'json'],
    'test-case-filter': 'FullyQualifiedName~.ATests.',
  });
  const all = strykerConfig({ base, project: 'MtgEngine.Api', mutate: [] });
  assert.equal('test-case-filter' in all, false);
});

/** A throwaway repository with the gate in it, one committed CRLF source file, then an edit. */
function fixtureRepo(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'gate-plan-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const git = (...a) =>
    execFileSync(
      'git',
      ['-c', 'user.name=t', '-c', 'user.email=t@t', '-c', 'core.autocrlf=false', ...a],
      {
        cwd: root,
      },
    );
  const write = (file, text) => {
    fs.mkdirSync(path.dirname(path.join(root, file)), { recursive: true });
    fs.writeFileSync(path.join(root, file), text);
  };
  for (const file of ['gate.js', 'changed-lines.js', 'mutation-report.js'])
    write(`tools/mutation/${file}`, fs.readFileSync(path.join(__dirname, file), 'utf8'));
  write(
    'tests/MtgEngine.Api.Tests/stryker-config.json',
    JSON.stringify({ 'stryker-config': { 'ignore-methods': ['Log*'] } }),
  );
  write('tests/MtgEngine.Api.Tests/FooTests.cs', 'public class FooTests { Foo f; }\r\n');
  write('tests/MtgEngine.Api.Tests/BarTests.cs', 'public class BarTests { }\r\n');
  // A test in a subfolder counts; build output and non-C# files do not.
  write('tests/MtgEngine.Api.Tests/Deep/DeepTests.cs', 'public class  DeepTests { Foo f; }\r\n');
  write('tests/MtgEngine.Api.Tests/bin/BinTests.cs', 'public class BinTests { Foo f; }\r\n');
  write('tests/MtgEngine.Api.Tests/obj/ObjTests.cs', 'public class ObjTests { Foo f; }\r\n');
  write('tests/MtgEngine.Api.Tests/notes.txt', 'class TxtTests { Foo f; }\r\n');
  write('MtgEngine.Api/Foo.cs', 'class Foo\r\n{\r\n    int A() => 1;\r\n}\r\n');
  git('init', '-q');
  git('add', '.');
  git('commit', '-qm', 'base');
  const edit = () => write('MtgEngine.Api/Foo.cs', 'class Foo\r\n{\r\n    int A() => 2;\r\n}\r\n');
  edit();
  const gate = (args, env = {}) =>
    spawnSync(process.execPath, ['tools/mutation/gate.js', ...args], {
      cwd: root,
      encoding: 'utf8',
      env: { ...process.env, ...env },
    });
  return { root, gate, git, write };
}

const planConfig = (root) =>
  JSON.parse(
    fs.readFileSync(path.join(root, '.mutation-gate', 'MtgEngine.Api.config.json'), 'utf8'),
  )['stryker-config'];

test('--plan prints the character spans CI mutates and the command, and writes the config', (t) => {
  const { root, gate, git } = fixtureRepo(t);
  const run = gate(['--plan', '--base', 'HEAD']);
  assert.equal(run.status, 0, run.stderr);
  const head = git('rev-parse', '--short=7', 'HEAD').toString().trim();
  assert.match(
    run.stdout,
    new RegExp(`^mutation plan: 1 changed source line\\(s\\) against ${head}$`, 'm'),
  );
  assert.match(run.stdout, /^Spans CI mutates in MtgEngine\.Api:$/m);
  // Line 3 starts after "class Foo\r\n{\r\n" (14 characters) and runs to its own CRLF.
  assert.match(run.stdout, /^ {2}\*\*\/Foo\.cs\{14\.\.32\}$/m);
  assert.match(
    run.stdout,
    /^ {2}cd tests\/MtgEngine\.Api\.Tests && dotnet stryker --config-file \.\.\/\.\.\/\.mutation-gate\/MtgEngine\.Api\.config\.json --output \.\.\/\.\.\/\.mutation-gate\/MtgEngine\.Api$/m,
  );
  assert.match(run.stdout, /^Then:\n {2}node tools\/mutation\/gate\.js --score$/m);
  const configFile = path.join(root, '.mutation-gate', 'MtgEngine.Api.config.json');
  assert.ok(run.stdout.includes(`\nConfig: ${configFile}\n`), run.stdout);
  // Exactly one command, under its heading, and nothing else before "Then:".
  assert.ok(
    run.stdout.includes(
      `\nRun from ${root}, one at a time:\n  cd tests/MtgEngine.Api.Tests && dotnet stryker ` +
        '--config-file ../../.mutation-gate/MtgEngine.Api.config.json --output ../../.mutation-gate/MtgEngine.Api\nThen:\n',
    ),
    run.stdout,
  );
  assert.doesNotMatch(run.stdout, /CI refuses/);
  // The test project's subfolders count; bin, obj and non-C# files do not.
  const filter = 'FullyQualifiedName~.DeepTests.|FullyQualifiedName~.FooTests.';
  assert.match(run.stdout, new RegExp(`^Test filter: ${filter.replace(/[.|]/g, '\\$&')}$`, 'm'));
  const config = planConfig(root);
  assert.deepEqual(config.mutate, ['**/Foo.cs{14..32}']);
  assert.equal(config['test-case-filter'], filter);
  assert.deepEqual(config['ignore-methods'], ['Log*']);
});

test('--plan suggests splitting only above MUTATION_MAX_LINES', (t) => {
  const { gate } = fixtureRepo(t);
  const run = gate(['--plan', '--base', 'HEAD'], { MUTATION_MAX_LINES: '0' });
  assert.match(
    run.stdout,
    /Over 0 lines. Consider whether to split the pull request. CI still measures it\./,
  );
  assert.match(run.stdout, /dotnet stryker/);
  const atCap = gate(['--plan', '--base', 'HEAD'], { MUTATION_MAX_LINES: '1' });
  assert.doesNotMatch(atCap.stdout, /split the pull request/);
});

test('--plan with no changed source writes no config and says so', (t) => {
  const { root, gate, git } = fixtureRepo(t);
  git('checkout', '--', 'MtgEngine.Api/Foo.cs');
  const run = gate(['--plan', '--base', 'HEAD']);
  assert.equal(run.status, 0);
  assert.match(run.stdout, /Nothing to mutate/);
  assert.equal(
    fs.existsSync(path.join(root, '.mutation-gate', 'MtgEngine.Api.config.json')),
    false,
  );
});

test('--plan runs every test when no test file names a changed type', (t) => {
  const { root, gate } = fixtureRepo(t);
  fs.rmSync(path.join(root, 'tests', 'MtgEngine.Api.Tests', 'FooTests.cs'));
  fs.rmSync(path.join(root, 'tests', 'MtgEngine.Api.Tests', 'Deep'), {
    recursive: true,
  });
  const run = gate(['--plan', '--base', 'HEAD']);
  assert.match(
    run.stdout,
    /^Test filter: \(none: no test file names a changed type; every test runs\)$/m,
  );
  assert.equal('test-case-filter' in planConfig(root), false);
});

test('--plan names an --out folder outside the repository by its absolute path', (t) => {
  const { gate } = fixtureRepo(t);
  const elsewhere = fs.mkdtempSync(path.join(os.tmpdir(), 'gate-out-'));
  t.after(() => fs.rmSync(elsewhere, { recursive: true, force: true }));
  const run = gate(['--plan', '--base', 'HEAD', '--out', elsewhere]);
  const slashed = elsewhere.split(path.sep).join('/');
  assert.ok(
    run.stdout.includes(
      `--config-file ${slashed}/MtgEngine.Api.config.json --output ${slashed}/MtgEngine.Api\n`,
    ),
    run.stdout,
  );
  assert.ok(run.stdout.includes(`gate.js --score --out ${elsewhere}\n`), run.stdout);
});

test('--plan takes a test filter from --filter', (t) => {
  const { root, gate } = fixtureRepo(t);
  gate(['--plan', '--base', 'HEAD', '--filter', 'FullyQualifiedName~Bar']);
  assert.equal(planConfig(root)['test-case-filter'], 'FullyQualifiedName~Bar');
});

test('--score without a plan says to run the plan', (t) => {
  const { gate } = fixtureRepo(t);
  const run = gate(['--score']);
  assert.equal(run.status, 1);
  assert.match(run.stdout, /No plan in .*\. Run --plan, then the commands it prints\./);
});

test('--score scores the plan report with the gate arithmetic, and asks for a missing report', (t) => {
  const { root, gate } = fixtureRepo(t);
  gate(['--plan', '--base', 'HEAD']);
  const missing = gate(['--score']);
  assert.equal(missing.status, 1);
  assert.match(missing.stdout, /No report for MtgEngine\.Api/);

  const mutant = (status, replacement) => ({
    id: replacement,
    mutatorName: 'Arithmetic',
    replacement,
    location: { start: { line: 3, column: 5 }, end: { line: 3, column: 18 } },
    status,
  });
  const reports = path.join(root, '.mutation-gate', 'MtgEngine.Api', 'reports');
  fs.mkdirSync(reports, { recursive: true });
  fs.writeFileSync(
    path.join(reports, 'mutation-report.json'),
    JSON.stringify({
      schemaVersion: '1',
      thresholds: { high: 80, low: 60 },
      files: {
        'C:/x/MtgEngine.Api/Foo.cs': {
          language: 'cs',
          source: '',
          mutants: [
            mutant('Killed', '3'),
            mutant('Killed', '1'),
            mutant('Survived', '0'),
            mutant('Killed', '-2'),
          ],
        },
      },
    }),
  );
  const run = gate(['--score']);
  assert.equal(run.status, 1);
  assert.match(run.stdout, /Mutation score: 75%/);
});

test('--score reads the source, so a Stryker disable with no reason on a changed line fails', (t) => {
  const { root, gate } = fixtureRepo(t);
  fs.writeFileSync(
    path.join(root, 'MtgEngine.Api', 'Foo.cs'),
    'class Foo\r\n{\r\n    int A() => 2; // Stryker disable once all\r\n}\r\n',
  );
  gate(['--plan', '--base', 'HEAD']);
  const reports = path.join(root, '.mutation-gate', 'MtgEngine.Api', 'reports');
  fs.mkdirSync(reports, { recursive: true });
  const killed = {
    id: '1',
    mutatorName: 'Arithmetic',
    replacement: '3',
    location: { start: { line: 3, column: 5 }, end: { line: 3, column: 18 } },
    status: 'Killed',
  };
  fs.writeFileSync(
    path.join(reports, 'mutation-report.json'),
    JSON.stringify({
      schemaVersion: '1',
      thresholds: { high: 80, low: 60 },
      files: {
        'C:/x/MtgEngine.Api/Foo.cs': {
          language: 'cs',
          source: '',
          mutants: [killed],
        },
      },
    }),
  );
  const run = gate(['--score']);
  assert.equal(run.status, 1, run.stdout);
  assert.match(run.stdout, /Mutation score: 100%/);
  assert.match(
    run.stdout,
    /Foo\.cs:3.* has a `Stryker disable` comment with no reason after a colon/,
  );
});

test('the gate clears its output folder before it runs', (t) => {
  const { root, gate, git } = fixtureRepo(t);
  git('checkout', '--', 'MtgEngine.Api/Foo.cs');
  const out = path.join(root, '.mutation-gate');
  fs.mkdirSync(path.join(out, 'MtgEngine.Api'), { recursive: true });
  fs.writeFileSync(path.join(out, 'MtgEngine.Api', 'stale.json'), '{}');
  const run = gate(['--base', 'HEAD'], {
    GITHUB_ACTIONS: '',
    GITHUB_STEP_SUMMARY: '',
  });
  assert.equal(run.status, 0, run.stdout);
  assert.match(fs.readFileSync(path.join(out, 'summary.md'), 'utf8'), /No changed source lines/);
  assert.equal(fs.existsSync(path.join(out, 'MtgEngine.Api')), false);
});

// Run the real CLI, Git diff, config writer and JSON reader. Replace only the external
// dotnet process. A timeout or missing file must leave earlier reports on disk.
const foo = 'MtgEngine.Api/Foo.cs';
const domain = 'MtgEngine.Domain/D.cs';
const lines = (n) => BOM + 'x;\r\n'.repeat(n);
const row = (line, status, end = line, replacement = '0') => ({
  id: String(line),
  mutatorName: 'Arithmetic',
  replacement,
  status,
  location: { start: { line, column: 1 }, end: { line: end, column: 2 } },
});

function splitFixture(t, n, source = lines(n)) {
  const { gate, root, write } = fixtureRepo(t);
  write(foo, source);
  write('runner.cjs', `
    const cp = require('node:child_process');
    const fs = require('node:fs');
    const path = require('node:path');
    const scripts = JSON.parse(process.env.REPLIES);
    cp.spawnSync = (file, args, options) => {
      require('node:assert/strict').equal(file, 'dotnet');
      require('node:assert/strict').deepEqual(args.slice(0, 2), ['stryker', '--config-file']);
      require('node:assert/strict').equal(args[3], '--output');
      const config = JSON.parse(fs.readFileSync(args[2]))['stryker-config'];
      fs.appendFileSync('calls', JSON.stringify({ config, timeout: options.timeout }) + '\\n');
      const reply = scripts.shift();
      if (reply === 'timeout') return { error: { code: 'ETIMEDOUT' } };
      if (reply === 'failed') return { status: 1 };
      const dir = path.join(args[4], 'reports');
      fs.mkdirSync(dir, { recursive: true });
      fs.writeFileSync(path.join(dir, 'mutation-report.json'), JSON.stringify(reply));
      return { status: 0 };
    };
  `);
  const read = (file) => fs.readFileSync(path.join(root, file), 'utf8');
  const invoke = (args, replies = [], env = {}) =>
    gate(['--base', 'HEAD', ...args], {
      NODE_OPTIONS: '--require=./runner.cjs',
      REPLIES: JSON.stringify(replies),
      GITHUB_ACTIONS: '',
      GITHUB_STEP_SUMMARY: '',
      GITHUB_OUTPUT: '',
      SHARD_RESULT: 'success',
      ...env,
    });
  const report = (...mutants) => ({
    schemaVersion: '1',
    files: { 'C:\\job\\MtgEngine.Api\\Foo.cs': { source: source.slice(1), mutants } },
  });
  const part = (id) => 'parts/mutation-shard-' + id;
  const shard = (id, ...replies) => invoke(['--shard', String(id), '--out', part(id)], replies);
  const merge = (env) => invoke(['--merge', 'parts'], [], env);
  const calls = () => read('calls').trim().split('\n').map((line) => JSON.parse(line));
  return { root, write, read, invoke, report, shard, merge, calls, part };
}

test('balances disjoint hunks in path order, reserving a job for each .NET project', () => {
  assert.deepEqual(splitShards({}), [{}]);
  assert.deepEqual(splitShards({ [domain]: [[1, 1]], [foo]: [[1, 1]] }), [
    { [foo]: [[1, 1]] }, { [domain]: [[1, 1]] },
  ]);
  const other = 'MtgEngine.Api/A.cs';
  assert.deepEqual(splitShards({ [foo]: [[4, 20]], [domain]: [[3, 5]], [other]: [[1, 2], [8, 9]] }), [
    { [other]: [[1, 2], [8, 9]], [foo]: [[4, 10]] },
    { [foo]: [[11, 20]] },
    { [domain]: [[3, 5]] },
  ]);
  assert.deepEqual(splitShards({ [domain]: [[1, 100]], [foo]: [[1, 1]] }), [
    { [foo]: [[1, 1]] }, { [domain]: [[1, 50]] }, { [domain]: [[51, 100]] },
  ]);
});

test('parallelises above 20 lines and caps the number of costly .NET starts', () => {
  const sizes = (parts) => parts.map((p) => require('./changed-lines').countLines(p));
  const files = (n) => ({ [foo]: [[1, n]] });
  for (const [n, expected] of [
    [1, [1]], [20, [20]], [21, [11, 10]], [40, [20, 20]], [41, [14, 14, 13]],
    [118, [40, 39, 39]], [400, [134, 133, 133]], [1000, [334, 333, 333]],
  ]) assert.deepEqual(sizes(splitShards(files(n))), expected);
  for (const [n, expected] of [
    [119, [119]], [120, [60, 60]], [179, [90, 89]], [180, [60, 60, 60]], [334, [112, 111, 111]],
  ]) assert.deepEqual(sizes(batches(files(n))), expected);
  assert.deepEqual(batches({}), []);
});

test('matrix emits numeric IDs, and merge fails with the complete missing scope over 400', (t) => {
  const { invoke, read, merge } = splitFixture(t, 1000);
  assert.equal(invoke(['--matrix'], [], { GITHUB_OUTPUT: 'output' }).stdout.trim(), '[1,2,3]');
  assert.equal(read('output'), 'shards=[1,2,3]\n');
  const run = merge();
  assert.equal(run.status, 1);
  assert.match(run.stdout, /Over 400 lines[\s\S]*0 of 1000 changed lines tested/);
  for (const range of ['1-334', '335-667', '668-1000'])
    assert.ok(run.stdout.includes(foo + ':' + range));
});

test('merge scores mutants together at exactly 80%, never votes by shard or accepts failed jobs', (t) => {
  const { shard, report, merge, read, calls } = splitFixture(t, 40);
  const alive = row(21, 'Survived');
  assert.equal(shard(1, report(...[1, 2, 3, 4].map((n) => row(n, 'Killed')))).status, 0);
  assert.equal(shard(2, report(alive), report(alive)).status, 0);
  const result = merge();
  assert.equal(result.status, 0, result.stdout + result.stderr);
  assert.match(result.stdout, /40 of 40 changed lines tested, 5 of 5 known mutants tested/);
  assert.match(result.stdout, /Mutation score: 80%/);
  assert.equal(read('.mutation-gate/full.md'), read('.mutation-gate/summary.md'));
  assert.equal(merge({ MUTATION_THRESHOLD: '80.01' }).status, 1);
  assert.equal(merge({ SHARD_RESULT: 'failure' }).status, 1);
  assert.equal(calls().length, 3);
});

test('one all-test rerun uses exact CRLF spans, keeps a crossing node and cannot fill a missing shard', (t) => {
  const { shard, report, merge, calls } = splitFixture(t, 40);
  const crossing = row(20, 'Survived', 22);
  const uncovered = row(1, 'NoCoverage');
  const neighbour = row(21, 'Killed');
  const run = shard(1, report(uncovered, row(2, 'Killed'), crossing, neighbour),
    report(row(1, 'Killed'), row(20, 'Killed', 22), neighbour));
  assert.equal(run.status, 0, run.stderr);
  const [first, second] = calls();
  assert.deepEqual(first.config.mutate, ['**/Foo.cs{0..159}', '!**/Foo.cs{80..159}']);
  assert.deepEqual(second.config.mutate, ['**/Foo.cs{0..1}', '**/Foo.cs{76..85}']);
  assert.equal(second.config['coverage-analysis'], 'off');
  assert.equal('test-case-filter' in second.config, false);
  assert.ok(second.timeout > 0 && second.timeout <= first.timeout && first.timeout <= 900000);
  const score = merge();
  assert.equal(score.status, 1);
  assert.match(score.stdout, /20 of 40 changed lines tested, 3 of 3 known mutants tested/);
  assert.match(score.stdout, /Mutation score: 100%[\s\S]*Foo.cs:21-40/);
});

test('a timeout in batch two retains the first batch and names pending survivors and untouched lines', (t) => {
  const { shard, report, merge, calls } = splitFixture(t, 400);
  const result = shard(1, report(row(1, 'Survived'), row(2, 'Killed'), row(68, 'Killed')), 'timeout');
  assert.equal(result.status, 1);
  assert.equal(calls().length, 2);
  const score = merge();
  assert.equal(score.status, 1);
  assert.match(score.stdout, /66 of 400 changed lines tested, 2 of 2 known mutants tested/);
  assert.match(score.stdout, /Mutation score: 50%/);
  assert.match(score.stdout, /Pass 2: MtgEngine.Api\/Foo.cs:1:1-1:2/);
  assert.match(score.stdout, /Foo.cs:68-134/);
  assert.doesNotMatch(score.stdout, /Pass 2 did not run/);
});

test('three finished batches share one rerun, whose timeout leaves all three reports', (t) => {
  const { shard, report, merge, calls } = splitFixture(t, 1000);
  const result = shard(1, ...[1, 113, 224].map((n) => report(row(n, 'Survived'))), 'timeout');
  assert.equal(result.status, 1);
  assert.deepEqual(calls().map((c) => c.config.mutate[0]), [
    '**/Foo.cs{0..3999}', '**/Foo.cs{448..3999}', '**/Foo.cs{892..3999}', '**/Foo.cs{0..1}',
  ]);
  assert.deepEqual(calls()[3].config.mutate, ['**/Foo.cs{0..1}', '**/Foo.cs{448..449}', '**/Foo.cs{892..893}']);
  const score = merge();
  assert.equal(score.status, 1);
  assert.match(score.stdout, /331 of 1000 changed lines tested, 3 of 3 known mutants tested/);
  assert.equal(score.stdout.match(/Pass 2: /g).length, 3);
});

test('a successful but empty rerun fails, retaining survivors and subtracting a pending line once', (t) => {
  const { shard, report, merge, calls } = splitFixture(t, 2);
  const first = report(row(2, 'Survived'), row(2, 'Survived', 2, '1'), row(1, 'Killed'));
  assert.equal(shard(1, first, report()).status, 0);
  assert.deepEqual(calls()[1].config.mutate, ['**/Foo.cs{4..5}']);
  const result = merge();
  assert.equal(result.status, 1);
  assert.match(result.stdout, /1 of 2 changed lines tested, 3 of 3 known mutants tested/);
  assert.match(result.stdout, /Pass 2 did not run 2 mutant/);
  assert.match(result.stdout, /Mutation score: 33.33%/);
});

test('a failed or malformed rerun keeps the score, says why and names the unfinished span', (t) => {
  const { shard, report, merge } = splitFixture(t, 1);
  for (const reply of ['timeout', 'failed', {}]) {
    assert.equal(shard(1, report(row(1, 'NoCoverage')), reply).status, 1);
    const result = merge();
    assert.equal(result.status, 1);
    assert.match(result.stdout, reply === 'timeout' ? /timeout after 15 minutes/ : /Stryker failed/);
    assert.match(result.stdout, /Mutation score: 0%[\s\S]*Pass 2: MtgEngine.Api\/Foo.cs:1:1-1:2/);
    assert.doesNotMatch(result.stdout, /Pass 2 did not run/);
  }
});

test('empty reports pass, but a stale base, wrong scope or broken file loses only its shard', (t) => {
  const { shard, report, merge, part, read, write } = splitFixture(t, 40);
  assert.equal(shard(1, report()).status, 0);
  assert.equal(shard(2, report()).status, 0);
  const result = merge();
  assert.equal(result.status, 0);
  assert.match(result.stdout, /40 of 40 changed lines tested, 0 of 0 known mutants tested/);
  const name = part(1) + '/result.json';
  const good = JSON.parse(read(name));
  for (const bad of [{ ...good, base: 'stale' }, { ...good, files: {} }, '{']) {
    write(name, typeof bad === 'string' ? bad : JSON.stringify(bad));
    const score = merge();
    assert.equal(score.status, 1);
    assert.match(score.stdout, /20 of 40 changed lines tested[\s\S]*Foo.cs:1-20/);
  }
});

test('merge applies one equivalent across a cut and still rejects a wide C# disable', (t) => {
  const source =
    lines(18) + '// Stryker disable all: no\r\n// mutation-gate equivalent `0`: equal\r\n' + lines(20).slice(1);
  const { shard, report, merge } = splitFixture(t, 40, source);
  const alive = report(row(21, 'Survived'), row(22, 'Survived'));
  assert.equal(shard(1, report(row(1, 'Killed'))).status, 0);
  assert.equal(shard(2, alive, alive).status, 0);
  const score = merge();
  assert.equal(score.status, 1);
  assert.match(score.stdout, /Mutation score: 50%.*1 excused/);
  assert.match(score.stdout, /Foo.cs:19.*Stryker disable once/);
  assert.match(score.stdout, /Foo.cs:21.*equivalent: equal/);
  assert.match(score.stdout, /Foo.cs:22.*Survived/);
});

test('local --score plans one filtered rerun and counts its kill', (t) => {
  const { invoke, report, read, write } = splitFixture(t, 2);
  invoke(['--plan', '--filter', 'Name~X']);
  const file = '.mutation-gate/MtgEngine.Api';
  write(file + '/reports/mutation-report.json', JSON.stringify(report(row(2, 'Survived'))));
  const pending = invoke(['--score']);
  assert.equal(pending.status, 1);
  assert.match(pending.stdout, /dotnet stryker .*MtgEngine.Api-rerun.config.json/);
  const cfg = JSON.parse(read(file + '-rerun.config.json'))['stryker-config'];
  assert.equal(cfg['test-case-filter'], 'Name~X');
  assert.equal(cfg['coverage-analysis'], 'off');
  assert.deepEqual(cfg.mutate, ['**/Foo.cs{4..5}']);
  write(file + '-rerun/reports/mutation-report.json', JSON.stringify(report(row(2, 'Killed'))));
  const score = invoke(['--score']);
  assert.equal(score.status, 0);
  assert.match(score.stdout, /Mutation score: 100%/);
});

test('workflow merges failed shards, keeps the time budget and isolates comment permissions', () => {
  const workflow = (name) =>
    fs.readFileSync(path.join(__dirname, '../../.github/workflows', name + '.yml'), 'utf8')
      .replaceAll('\r\n', '\n');
  const yaml = workflow('mutation');
  const [readOnly, comment] = yaml.split('\n  comment:');
  assert.match(readOnly, /permissions:\n  contents: read/);
  assert.doesNotMatch(readOnly, /: write/);
  assert.match(readOnly, /MUTATION_THRESHOLD: '80'[\s\S]*MUTATION_MAX_LINES: '400'[\s\S]*MUTATION_TIMEOUT_MIN: '15'/);
  assert.match(readOnly, /--matrix[\s\S]*fail-fast: false[\s\S]*fromJSON\(needs.plan.outputs.shards\)/);
  assert.match(readOnly, /--shard "\$SHARD"[\s\S]*!cancelled\(\)[\s\S]*name: mutation-shard-\$\{\{ matrix.shard \}\}/);
  assert.match(readOnly, /needs: \[plan, shard\]\n    if: \$\{\{ !cancelled\(\) \}\}/);
  assert.match(readOnly, /pattern: mutation-shard-\*[\s\S]*SHARD_RESULT: \$\{\{ needs.shard.result \}\}[\s\S]*--merge[\s\S]*name: mutation-report/);
  assert.match(comment, /head.repo.full_name == github.repository[\s\S]*pull-requests: write/);
  assert.doesNotMatch(comment, /checkout|node |dotnet |tools\//);
  const ci = workflow('ci');
  assert.match(ci, /group: ci-\$\{\{ github.event.pull_request.number \|\| github.sha \}\}\n  cancel-in-progress: \$\{\{ github.event_name == 'pull_request' \}\}/);
  assert.match(ci, /\n  build-test:\n/);
});

test('a changed token at EOF fits the exclusive Stryker end bound without a trailing newline', () => {
  assert.deepEqual(characterSpans(BOM + 'x;\r\n42', [[2, 2]]), [[4, 6]]);
});

test('a no-source matrix skips .NET setup and passes without a shard download', (t) => {
  const { gate, git, root } = fixtureRepo(t);
  git('checkout', '--', foo);
  const result = gate(['--base', 'HEAD', '--matrix'], { GITHUB_OUTPUT: 'output' });
  assert.equal(result.stdout.trim(), '[1]');
  assert.equal(fs.readFileSync(path.join(root, 'output'), 'utf8'), 'shards=[1]\nempty=true\n');
  const merged = gate(['--merge', 'parts', '--base', 'HEAD'], { GITHUB_STEP_SUMMARY: '' });
  assert.equal(merged.status, 0);
  assert.match(merged.stdout, /No changed source lines to mutate/);
  const workflow = fs.readFileSync(
    path.join(__dirname, '../../.github/workflows/mutation.yml'), 'utf8',
  );
  for (const step of ['uses: actions/setup-dotnet@v4', 'run: dotnet tool restore'])
    assert.ok(workflow.replaceAll('\r\n', '\n').includes(step + "\n        if: needs.plan.outputs.empty != 'true'"));
});

test('a malformed first report cannot pass as zero mutants', (t) => {
  const { shard, merge } = splitFixture(t, 2);
  assert.equal(shard(1, { files: [] }).status, 1);
  const result = merge();
  assert.equal(result.status, 1);
  assert.match(result.stdout, /0 of 2 changed lines tested[\s\S]*Foo.cs:1-2/);
});
