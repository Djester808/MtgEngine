// Kept identical in MtgEngine and mtg-client (tools/mutation/).
//
//   node --test tools/mutation/

const { describe, test } = require('node:test');
const assert = require('node:assert/strict');
const { evaluate, annotations, MARKER } = require('./mutation-report');

const SOURCE = ['line 1', 'if (a < b) return a;', 'return b;', 'line 4', 'line 5'].join('\n');

let nextColumn = 0;
function mutant(line, status, extra = {}) {
  nextColumn += 1;
  return {
    id: String(nextColumn),
    mutatorName: extra.mutatorName ?? 'EqualityOperator',
    replacement: extra.replacement ?? 'a <= b',
    location: { start: { line, column: nextColumn }, end: { line, column: nextColumn + 5 } },
    status,
    statusReason: extra.statusReason,
  };
}
const report = (mutants, file = 'src/x.ts') => ({ files: { [file]: { source: SOURCE, mutants } } });
const changed = (ranges = [[2, 3]]) => ({
  base: 'abcdef1234',
  files: { 'src/x.ts': ranges },
  lineCount: 2,
});
const noSource = () => null;
const run = (over) =>
  evaluate({
    changed: changed(),
    reports: [],
    threshold: 80,
    maxLines: 400,
    timeoutMinutes: 15,
    runner: 'ok',
    readSource: noSource,
    ...over,
  });

describe('score', () => {
  test('counts killed and timed-out mutants as detected, survived and uncovered as not', () => {
    const result = run({
      reports: [
        report([
          mutant(2, 'Killed'),
          mutant(2, 'Timeout'),
          mutant(3, 'Survived'),
          mutant(3, 'NoCoverage'),
        ]),
      ],
    });
    assert.equal(result.score, 50);
    assert.deepEqual(
      [
        result.counts.killed,
        result.counts.timeout,
        result.counts.survived,
        result.counts.noCoverage,
      ],
      [1, 1, 1, 1],
    );
    assert.equal(result.pass, false);
  });

  test('leaves out compile errors, and mutants that start on an unchanged line', () => {
    const result = run({
      reports: [
        report([
          mutant(2, 'Killed'),
          mutant(2, 'CompileError'),
          mutant(4, 'Survived'),
          mutant(1, 'NoCoverage'),
        ]),
      ],
    });
    assert.equal(result.score, 100);
    assert.equal(result.counts.notRun, 1);
    assert.deepEqual(result.undetected, []);
  });

  test('passes at exactly the threshold and fails just below it', () => {
    const fourOfFive = [1, 2, 3, 4].map(() => mutant(2, 'Killed')).concat(mutant(3, 'Survived'));
    assert.equal(run({ reports: [report(fourOfFive)] }).pass, true);
    assert.equal(run({ reports: [report(fourOfFive)], threshold: 80.01 }).pass, false);
  });

  test('passes when no mutant lands on the changed lines', () => {
    const result = run({ reports: [report([mutant(5, 'Survived')])] });
    assert.equal(result.score, null);
    assert.equal(result.pass, true);
  });

  test('matches an absolute Windows report path to the changed path', () => {
    const result = run({ reports: [report([mutant(2, 'Survived')], 'D:\\a\\repo\\src\\x.ts')] });
    assert.equal(result.counts.survived, 1);
    assert.equal(result.undetected[0].path, 'src/x.ts');
    assert.equal(result.undetected[0].original, 'if (a < b) return a;');
  });

  test('does not match a report file whose name only ends with the changed path', () => {
    const result = run({ reports: [report([mutant(2, 'Survived')], 'D:\\a\\repo\\notsrc\\x.ts')] });
    assert.equal(result.counts.survived, 0);
  });
});

describe('two passes', () => {
  test('a mutant the second pass kills counts as killed', () => {
    const first = mutant(2, 'Survived');
    const second = { ...first, status: 'Killed' };
    const result = run({ reports: [report([first]), report([second])] });
    assert.equal(result.score, 100);
  });

  test('a mutant the first pass killed stays killed whatever the second says', () => {
    const first = mutant(2, 'Killed');
    const second = { ...first, status: 'Survived' };
    const result = run({ reports: [report([first]), report([second])] });
    assert.equal(result.score, 100);
  });
});

describe('ignores', () => {
  test('lists an ignored mutant with its reason and leaves it out of the score', () => {
    const result = run({
      reports: [
        report([
          mutant(2, 'Killed'),
          mutant(3, 'Ignored', { statusReason: 'equivalent: the page does not scroll' }),
        ]),
      ],
    });
    assert.equal(result.score, 100);
    assert.equal(result.ignored.length, 1);
    assert.match(result.markdown, /Ignored mutants \(check each reason\) \(1\)/);
    assert.match(result.markdown, /equivalent: the page does not scroll/);
  });

  test("drops Stryker's own filtered mutants without listing them as ignores", () => {
    const result = run({
      reports: [
        report([
          mutant(2, 'Ignored', { statusReason: 'Removed by mutate filter' }),
          mutant(3, 'Ignored', { statusReason: 'Removed by block already covered filter' }),
        ]),
      ],
    });
    assert.equal(result.ignored.length, 0);
    assert.doesNotMatch(result.markdown, /Ignored mutants/);
  });

  test('fails a Stryker disable comment on a changed line that gives no reason', () => {
    const text =
      'a\n// Stryker disable next-line all\nb\n// Stryker disable once all : equivalent, logging only\n';
    const result = run({ changed: changed([[2, 4]]), readSource: () => text });
    assert.equal(result.pass, false);
    assert.equal(result.problems.length, 1);
    assert.match(result.problems[0], /src\/x\.ts:2 has a `Stryker disable` comment with no reason/);
  });

  test('ignores a reasonless disable comment on an unchanged line', () => {
    const result = run({
      changed: changed([[1, 1]]),
      readSource: () => 'a\n// Stryker disable all\n',
    });
    assert.equal(result.pass, true);
  });
});

describe('runner outcomes', () => {
  test('nothing to mutate passes and says so', () => {
    const result = run({ runner: 'none', changed: { base: 'abc', files: {}, lineCount: 0 } });
    assert.equal(result.pass, true);
    assert.match(result.markdown, /No changed source lines to mutate/);
  });

  for (const [runner, words] of [
    ['too-large', /edits 2 source lines; the gate runs on at most 400/],
    ['timeout', /did not finish inside 15 minutes/],
    ['failed', /failed before it produced a report/],
  ]) {
    test(`${runner} fails with the reason`, () => {
      // A first pass that finished before the run failed lists no mutant as if it were measured.
      const result = run({ runner, reports: [report([mutant(2, 'Survived')])] });
      assert.equal(result.pass, false);
      assert.deepEqual(result.undetected, []);
      assert.match(result.problems[0], words);
      assert.match(result.markdown, /## Mutation gate: FAIL/);
    });
  }
});

describe('comment', () => {
  test('starts with the marker the workflow finds its comment by', () => {
    assert.ok(run({ reports: [report([mutant(2, 'Killed')])] }).markdown.startsWith(MARKER));
  });

  test('keeps mutant text from breaking out of its code span or table cell', () => {
    const result = run({
      reports: [report([mutant(2, 'Survived', { replacement: 'a `|` b\nc' })])],
    });
    const row = result.markdown.split('\n').find((l) => l.startsWith('| src/x.ts:2'));
    assert.match(row, /`a '\\\|' b c`/);
  });

  test('puts each surviving mutant on its line as an annotation', () => {
    const result = run({ reports: [report([mutant(3, 'NoCoverage', { replacement: '100%' })])] });
    assert.deepEqual(annotations(result), [
      '::warning file=src/x.ts,line=3,title=Mutant not killed::NoCoverage: EqualityOperator -> 100%25',
    ]);
  });
});
