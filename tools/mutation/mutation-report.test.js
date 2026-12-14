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
    assert.match(result.markdown, /Excused mutants \(check each reason\) \(1\)/);
    assert.match(result.markdown, /equivalent: the page does not scroll/);
  });

  test('reads the reason from the disable comment above when Stryker.NET does not report it', () => {
    const source = [
      'void A() {',
      '    // Stryker disable once Equality : value == min returns min either way',
      '',
      '    if (value < min)',
      '        return min;',
      '    // Stryker disable once all',
      '    Log(x);',
    ].join('\n');
    const at = (line) => ({
      ...mutant(line, 'Ignored', { statusReason: 'Ignored via code comment.' }),
    });
    const result = run({
      changed: changed([[1, 7]]),
      reports: [{ files: { 'src/x.ts': { source, mutants: [at(4), at(7), at(1)] } } }],
    });
    assert.deepEqual(
      result.ignored.map((m) => [m.line, m.reason]),
      [
        [1, 'Ignored via code comment.'],
        [4, 'value == min returns min either way'],
        [7, 'Ignored via code comment.'],
      ],
    );
  });

  for (const [title, lines] of [
    ['more than three lines up', ['// Stryker disable once all : far away', '', '', '', 'x < y']],
    [
      'behind a nearer comment that gives none',
      ['// Stryker disable once all : outer', '// Stryker disable once all', 'x < y'],
    ],
  ])
    test(`does not borrow the reason of a disable comment ${title}`, () => {
      const source = lines.join('\n');
      const last = lines.length;
      const result = run({
        changed: changed([[1, last]]),
        reports: [
          {
            files: {
              'src/x.ts': {
                source,
                mutants: [mutant(last, 'Ignored', { statusReason: 'Ignored via code comment.' })],
              },
            },
          },
        ],
      });
      assert.equal(result.ignored[0].reason, 'Ignored via code comment.');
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
    assert.doesNotMatch(result.markdown, /Excused mutants/);
  });

  test('reads a disable reason written on the mutant line itself', () => {
    const source = 'x < y // Stryker disable once all : same line';
    const result = run({
      changed: changed([[1, 1]]),
      reports: [
        {
          files: {
            'src/x.ts': {
              source,
              mutants: [mutant(1, 'Ignored', { statusReason: 'Ignored via code comment.' })],
            },
          },
        },
      ],
    });
    assert.equal(result.ignored[0].reason, 'same line');
  });

  test("keeps Stryker's own reason for an ignore that did not come from a comment", () => {
    const source = '// Stryker disable once all : a comment nearby\nLog(x);';
    const result = run({
      changed: changed([[1, 2]]),
      reports: [
        {
          files: {
            'src/x.ts': {
              source,
              mutants: [mutant(2, 'Ignored', { statusReason: 'Removed by method filter' })],
            },
          },
        },
      ],
    });
    assert.equal(result.ignored[0].reason, 'Removed by method filter');
  });
});

describe('mutation-gate equivalent', () => {
  const source = [
    'function clamp() {',
    '  // mutation-gate equivalent `value <= min`: value == min returns min either way',
    '  if (value < min) return min;',
    '}',
  ].join('\n');
  const on3 = (status, replacement) =>
    mutant(3, status, { replacement, mutatorName: 'EqualityOperator' });
  const evaluateOn = (mutants, text = source) =>
    run({
      changed: changed([[1, 4]]),
      reports: [{ files: { 'src/x.ts': { source: text, mutants } } }],
      readSource: () => text,
    });

  test('excuses only the surviving mutant it names, and counts the rest', () => {
    const result = evaluateOn([
      on3('Survived', 'value <= min'),
      on3('Survived', 'value >= min'),
      on3('Killed', 'false'),
    ]);
    assert.deepEqual(
      result.ignored.map((m) => [m.replacement, m.reason]),
      [['value <= min', 'equivalent: value == min returns min either way']],
    );
    assert.deepEqual(
      result.undetected.map((m) => m.replacement),
      ['value >= min'],
    );
    assert.equal(result.score, 50);
  });

  test('reads a marker written at the end of the mutant line itself', () => {
    const text = [
      'function clamp() {',
      '',
      '  if (value < min) return min; // mutation-gate equivalent `value <= min`: same line',
      '}',
    ].join('\n');
    const result = evaluateOn([on3('Survived', 'value <= min')], text);
    assert.equal(result.ignored[0].reason, 'equivalent: same line');
  });

  test('leaves a mutant a test killed as killed', () => {
    const result = evaluateOn([on3('Killed', 'value <= min')]);
    assert.equal(result.counts.killed, 1);
    assert.equal(result.ignored.length, 0);
  });

  test('fails a marker with no reason, even when the mutant text holds a colon', () => {
    const text = source.replace(
      '`value <= min`: value == min returns min either way',
      '`a ? b : c`',
    );
    const result = evaluateOn([on3('Survived', 'a ? b : c')], text);
    assert.equal(result.pass, false);
    assert.match(
      result.problems.at(-1),
      /src\/x\.ts:2 has a `mutation-gate equivalent` comment with no reason/,
    );
  });
});

describe('disable comments', () => {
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
