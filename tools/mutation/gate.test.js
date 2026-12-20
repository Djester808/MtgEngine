//   node --test tools/mutation/gate.test.js

const { test } = require('node:test');
const assert = require('node:assert/strict');
const { execFileSync, spawnSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { characterSpans, byProject, testCaseFilter, strykerConfig } = require('./gate');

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

test('filters the tests to every class in a test file that names a changed type as a whole word', () => {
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
    'FullyQualifiedName~.CardTests.|FullyQualifiedName~.DeckHelpers.|FullyQualifiedName~.DeckServiceTests.',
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
  write('MtgEngine.Api/Foo.cs', 'class Foo\r\n{\r\n    int A() => 1;\r\n}\r\n');
  git('init', '-q');
  git('add', '.');
  git('commit', '-qm', 'base');
  write('MtgEngine.Api/Foo.cs', 'class Foo\r\n{\r\n    int A() => 2;\r\n}\r\n');
  const gate = (...a) =>
    spawnSync(process.execPath, ['tools/mutation/gate.js', ...a], { cwd: root, encoding: 'utf8' });
  return { root, gate };
}

test('--plan prints the character spans CI mutates and the command, and writes the config', (t) => {
  const { root, gate } = fixtureRepo(t);
  const run = gate('--plan', '--base', 'HEAD');
  assert.equal(run.status, 0, run.stderr);
  // Line 3 starts after "class Foo\r\n{\r\n" (14 characters) and runs to its own CRLF.
  assert.match(run.stdout, /^ {2}\*\*\/Foo\.cs\{14\.\.32\}$/m);
  assert.match(
    run.stdout,
    /^ {2}cd tests\/MtgEngine\.Api\.Tests && dotnet stryker --config-file \.\.\/\.\.\/\.mutation-gate\/MtgEngine\.Api\.config\.json --output \.\.\/\.\.\/\.mutation-gate\/MtgEngine\.Api$/m,
  );
  const config = JSON.parse(
    fs.readFileSync(path.join(root, '.mutation-gate', 'MtgEngine.Api.config.json'), 'utf8'),
  )['stryker-config'];
  assert.deepEqual(config.mutate, ['**/Foo.cs{14..32}']);
  assert.equal(config['test-case-filter'], 'FullyQualifiedName~.FooTests.');
  assert.deepEqual(config['ignore-methods'], ['Log*']);
});

test('--plan names an --out folder outside the repository by its absolute path', (t) => {
  const { gate } = fixtureRepo(t);
  const elsewhere = fs.mkdtempSync(path.join(os.tmpdir(), 'gate-out-'));
  t.after(() => fs.rmSync(elsewhere, { recursive: true, force: true }));
  const run = gate('--plan', '--base', 'HEAD', '--out', elsewhere);
  const slashed = elsewhere.split(path.sep).join('/');
  assert.ok(
    run.stdout.includes(
      `--config-file ${slashed}/MtgEngine.Api.config.json --output ${slashed}/MtgEngine.Api\n`,
    ),
    run.stdout,
  );
});

test('--plan takes a test filter from --filter', (t) => {
  const { root, gate } = fixtureRepo(t);
  gate('--plan', '--base', 'HEAD', '--filter', 'FullyQualifiedName~Bar');
  const config = JSON.parse(
    fs.readFileSync(path.join(root, '.mutation-gate', 'MtgEngine.Api.config.json'), 'utf8'),
  )['stryker-config'];
  assert.equal(config['test-case-filter'], 'FullyQualifiedName~Bar');
});

test('--score scores the plan report with the gate arithmetic, and asks for a missing report', (t) => {
  const { root, gate } = fixtureRepo(t);
  gate('--plan', '--base', 'HEAD');
  assert.match(gate('--score').stdout, /No report for MtgEngine\.Api/);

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
  const run = gate('--score');
  assert.equal(run.status, 1);
  assert.match(run.stdout, /Mutation score: 75%/);
});
