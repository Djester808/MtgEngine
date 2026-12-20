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
const { characterSpans, byProject, testCaseFilter, strykerConfig } = require('./gate');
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
  return { root, gate, git };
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

test('--plan says when CI will refuse a change over MUTATION_MAX_LINES', (t) => {
  const { gate } = fixtureRepo(t);
  const run = gate(['--plan', '--base', 'HEAD'], { MUTATION_MAX_LINES: '0' });
  assert.match(
    run.stdout,
    /CI refuses this change: 1 lines is over MUTATION_MAX_LINES \(0\)\. Split the pull request, or raise the cap in the workflow and say why\./,
  );
  assert.match(run.stdout, /dotnet stryker/);
  const atCap = gate(['--plan', '--base', 'HEAD'], { MUTATION_MAX_LINES: '1' });
  assert.doesNotMatch(atCap.stdout, /CI refuses/);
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
