// Shared report cases from mtg-client#331 plus API-only ConfigureAwait tests.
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

  test('a fully tested import-only edit passes with no mutant on the changed line', () => {
    const source = "import type { X } from './x';\nx();";
    const result = run({
      changed: { ...changed([[1, 1]]), lineCount: 1 },
      reports: [{ files: { 'src/x.ts': { source, mutants: [mutant(2, 'Survived')] } } }],
      readSource: () => source,
    });
    assert.equal(result.score, null);
    assert.equal(result.pass, true);
    assert.match(result.markdown, /Mutation score: n\/a \(no mutant on the changed lines\)/);
    assert.match(result.markdown, /1 of 1 changed lines tested, 0 of 0 known mutants tested/);
  });

  test('one known mutant that could not compile fails even with all lines tested', () => {
    const result = run({ reports: [report([mutant(2, 'CompileError')])] });
    assert.equal(result.score, null);
    assert.equal(result.pass, false);
    assert.match(result.markdown, /2 of 2 changed lines tested, 0 of 1 known mutants tested/);
    assert.deepEqual(result.problems, ['No known mutant was scored, so nothing was measured.']);
    assert.doesNotMatch(result.markdown, /no mutant on the changed lines/i);
  });

  test('zero known mutants cannot excuse a missing span or an untested line', () => {
    for (const gap of [{ missing: ['src/x.ts:3-3'] }, { testedLines: 1 }]) {
      const result = run(gap);
      assert.equal(result.pass, false);
      assert.match(result.markdown, /incomplete.*nothing was measured/i);
      assert.doesNotMatch(result.markdown, /no mutant on the changed lines/i);
    }
  });

  test('a mix of excused mutants and compile errors still measures nothing', () => {
    const result = run({ reports: [report([mutant(2, 'Ignored'), mutant(3, 'CompileError')])] });
    assert.equal(result.pass, false);
    assert.match(result.markdown, /nothing was measured/i);
    assert.match(result.markdown, /0 of 2 known mutants tested/);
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

describe('crossing mutants', () => {
  const filtered = (start, end, statusReason = 'Removed by mutate filter') => {
    const m = mutant(start, 'Ignored', { statusReason });
    m.location.end.line = end;
    return m;
  };

  test('lists only mutate-filter removals extending past their starting hunk', () => {
    const result = run({
      changed: { ...changed([[2, 3], [5, 5]]), lineCount: 3 },
      reports: [
        report([
          mutant(2, 'Killed'),
          filtered(1, 4),
          filtered(2, 3),
          filtered(2, 5),
          filtered(3, 4),
          filtered(3, 5, 'Removed by block already covered filter'),
          filtered(3, 5, 'Outside the batch (mutate filter)'),
        ]),
      ],
    });
    assert.equal(result.known, 3);
    assert.equal(result.counts.notRun, 2);
    assert.equal(result.counts.ignored, 0);
    assert.equal(result.scored, 1);
    assert.equal(result.score, 100);
    assert.equal(result.pass, true);
    assert.equal(
      result.markdown.split('### Crossed a change boundary (not run)\n\n')[1],
      '- `src/x.ts:2-5`\n- `src/x.ts:3-4`\n',
    );
  });

  test('a crossing mutant alone fails with one explanation and no excuse', () => {
    const result = run({ reports: [report([filtered(3, 4)])] });
    assert.equal(result.pass, false);
    assert.deepEqual(result.problems, ['No known mutant was scored, so nothing was measured.']);
    assert.match(result.markdown, /0 of 1 known mutants tested/);
    assert.doesNotMatch(result.markdown, /no mutant on the changed lines|Excused mutants/);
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

  test('does not excuse a mutant whose replacement differs from the one the marker names', () => {
    const result = evaluateOn([on3('Survived', 'value >= min')]);
    assert.equal(result.ignored.length, 0);
    assert.deepEqual(
      result.undetected.map((m) => m.replacement),
      ['value >= min'],
    );
    assert.equal(result.pass, false);
  });

  test('matches the replacement with its whitespace squashed', () => {
    const result = evaluateOn([on3('Survived', 'value  <=\n min')]);
    assert.equal(result.ignored.length, 1);
  });

  test('reads a marker written at the end of the mutant line itself', () => {
    const text = [
      'function clamp() {',
      '',
      '  if (value < min) return min; // mutation-gate equivalent `value <= min`: same line  ',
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
      /`src\/x\.ts:2` has a `mutation-gate equivalent` comment with no reason/,
    );
  });

  test('a marker with no reason excuses nothing, even on an unchanged line', () => {
    const text = source.replace(': value == min returns min either way', '');
    const result = run({
      changed: changed([[3, 3]]),
      reports: [{ files: { 'src/x.ts': { source: text, mutants: [on3('Survived', 'value <= min')] } } }],
      readSource: () => text,
    });
    assert.equal(result.ignored.length, 0);
    assert.deepEqual(
      result.undetected.map((m) => m.replacement),
      ['value <= min'],
    );
  });

  test('one marker excuses only the nearest of several identical mutants', () => {
    const text = [
      '// mutation-gate equivalent `true`: the guard is checked again below',
      'if (a) x();',
      'if (b) y();',
      'if (c) z();',
    ].join('\n');
    const on = (line) => mutant(line, 'Survived', { replacement: 'true', mutatorName: 'ConditionalExpression' });
    const result = evaluateOn([on(4), on(2), on(3)], text);
    assert.deepEqual(
      result.ignored.map((m) => m.line),
      [2],
    );
    assert.deepEqual(
      result.undetected.map((m) => m.line),
      [3, 4],
    );
  });

  test('on one line, a marker excuses the first identical mutant and leaves the second', () => {
    const text = [
      '',
      '// mutation-gate equivalent `true`: the first check is repeated',
      'if (a && a) x();',
      '',
    ].join('\n');
    const second = mutant(3, 'Survived', { replacement: 'true' });
    const first = mutant(3, 'Survived', { replacement: 'true' });
    [first.location.start.column, second.location.start.column] = [5, 10];
    const result = evaluateOn([second, first], text);
    assert.deepEqual(
      result.ignored.map((m) => m.column),
      [5],
    );
    assert.deepEqual(
      result.undetected.map((m) => m.column),
      [10],
    );
  });

  test('two markers excuse two identical mutants', () => {
    const text = [
      '// mutation-gate equivalent `true`: a is checked again below',
      '// mutation-gate equivalent `true`: b is checked again below',
      'if (a) x();',
      'if (b) y();',
    ].join('\n');
    const on = (line) => mutant(line, 'Survived', { replacement: 'true' });
    const result = evaluateOn([on(3), on(4)], text);
    assert.deepEqual(
      result.ignored.map((m) => [m.line, m.reason]),
      [
        [3, 'equivalent: a is checked again below'],
        [4, 'equivalent: b is checked again below'],
      ],
    );
  });

  for (const [gap, excused] of [
    [3, true],
    [4, false],
  ]) {
    test(`a marker ${gap} lines above its mutant ${excused ? 'reaches' : 'does not reach'} it`, () => {
      const lines = ['// mutation-gate equivalent `true`: reach', ...Array(gap - 1).fill(''), 'if (a) x();'];
      const result = evaluateOn([mutant(gap + 1, 'Survived', { replacement: 'true' })], lines.join('\n'));
      assert.equal(result.ignored.length, excused ? 1 : 0);
    });
  }

  test('a marker does not reach a mutant above it', () => {
    const text = ['if (a) x();', '// mutation-gate equivalent `true`: below only', ''].join('\n');
    const result = evaluateOn([mutant(1, 'Survived', { replacement: 'true' })], text);
    assert.equal(result.ignored.length, 0);
  });
});

describe('disable comments', () => {
  test('fails a Stryker disable comment on a changed line that gives no reason', () => {
    const text =
      'a\n// Stryker disable next-line all\nb\n// Stryker disable next-line all: equivalent, logging only\n';
    const result = run({
      changed: changed([[2, 4]]),
      reports: [report([mutant(3, 'Killed')])],
      readSource: () => text,
    });
    assert.equal(result.pass, false);
    assert.equal(result.problems.length, 1);
    assert.match(result.problems[0], /`src\/x\.ts:2` has a `Stryker disable` comment with no reason/);
  });

  for (const [file, good, wide] of [
    [
      'src/x.ts',
      'next-line',
      [
        '// Stryker disable all: legacy',
        '// Stryker disable once all: legacy',
        '// Stryker disable EqualityOperator: legacy',
        '// Stryker disable all: legacy; see Stryker disable next-line',
        '// Stryker disable next-line all: x /* Stryker disable all: y */',
        '// note: Stryker disable next-line all: legacy',
      ],
    ],
    [
      'Api/X.cs',
      'once',
      [
        '// Stryker disable all: legacy',
        '// Stryker disable next-line all: legacy',
        '// Stryker disable Equality: legacy',
        '// Stryker disable all: legacy; see Stryker disable once',
        '// Stryker disable once all: x /* Stryker disable all: y */',
        '// note: Stryker disable once all: legacy',
      ],
    ],
  ]) {
    for (const comment of wide) {
      test(`fails \`${comment}\` on a changed line of ${file}`, () => {
        const text = `a\n${comment}\nb\n`;
        const result = run({
          changed: { base: 'abc', files: { [file]: [[2, 2]] }, lineCount: 1 },
          reports: [report([mutant(2, 'Killed')], file)],
          readSource: () => text,
        });
        assert.equal(result.pass, false);
        assert.deepEqual(result.problems, [
          `\`${file}:2\` has a \`Stryker disable\` that is not one comment opening with ` +
            `\`Stryker disable ${good}\`; Stryker would turn mutation off for the rest of the file.`,
        ]);
      });
    }

    for (const comment of [
      `// Stryker disable ${good} all: logging only`,
      `x(); //Stryker disable ${good} Equality: logging only`,
      `/* Stryker disable ${good} all: logging only */`,
    ]) {
      test(`accepts \`${comment}\` in ${file}`, () => {
        const text = `a\n${comment}\nb\n`;
        const result = run({
          changed: { base: 'abc', files: { [file]: [[2, 2]] }, lineCount: 1 },
          reports: [report([mutant(2, 'Killed')], file)],
          readSource: () => text,
        });
        assert.deepEqual(result.problems, []);
      });
    }
  }

  test('ignores a file-wide disable on an unchanged line', () => {
    const result = run({
      changed: changed([[1, 1]]),
      reports: [report([mutant(1, 'Killed')])],
      readSource: () => 'a\n// Stryker disable all: legacy\n',
    });
    assert.equal(result.pass, true);
  });

  test('fails when every mutant on the changed lines is excused and none is scored', () => {
    const result = run({
      reports: [
        report([
          mutant(2, 'Ignored', { statusReason: 'Ignored via code comment.' }),
          mutant(3, 'Ignored', { statusReason: 'Ignored via code comment.' }),
        ]),
      ],
    });
    assert.equal(result.score, null);
    assert.equal(result.pass, false);
    assert.match(result.problems[0], /Every mutant on the changed lines is excused \(2\)/);
  });

  test('passes when one mutant is scored and killed beside the excused ones', () => {
    const result = run({
      reports: [
        report([
          mutant(2, 'Ignored', { statusReason: 'Ignored via code comment.' }),
          mutant(3, 'Killed'),
        ]),
      ],
    });
    assert.equal(result.pass, true);
  });

  test('lists every survivor even after the fiftieth', () => {
    const result = run({
      reports: [
        report(
          Array.from({ length: 51 }, (_, i) =>
            mutant(2, 'Survived', { replacement: 'replacement ' + i }),
          ),
        ),
      ],
    });
    assert.equal(result.markdown.match(/\| Survived \|/g).length, 51);
    assert.match(result.markdown, /replacement 50/);
  });

  test('ignores a reasonless disable comment on an unchanged line', () => {
    const result = run({
      changed: changed([[1, 1]]),
      reports: [report([mutant(1, 'Killed')])],
      readSource: () => 'a\n// Stryker disable all\n',
    });
    assert.equal(result.pass, true);
  });
});

describe('ConfigureAwait flips', () => {
  const FILE = 'MtgEngine.Api/Services/X.cs';
  const CODE = [
    'var a = 1;',
    'await db.SaveChangesAsync(ct).ConfigureAwait(false);',
    'var b = flag == false;',
  ].join('\n');
  const AWAIT_LINE = CODE.split('\n')[1];
  const FALSE_AT = AWAIT_LINE.indexOf('false') + 1;
  const cs = (mutants) => ({ files: { [FILE]: { source: CODE, mutants } } });
  const at = (line, column, width, status, extra = {}) => ({
    id: `${line}:${column}`,
    mutatorName: extra.mutatorName ?? 'Boolean mutation',
    replacement: extra.replacement ?? 'true',
    location: { start: { line, column }, end: { line, column: column + width } },
    status,
  });
  const result = (mutants) =>
    run({
      changed: { base: 'abcdef1234', files: { [FILE]: [[1, 3]] }, lineCount: 3 },
      reports: [cs(mutants)],
    });

  test('excuses the false to true flip and keeps the removal of the awaited statement scored', () => {
    const r = result([
      at(2, FALSE_AT, 5, 'Survived'),
      at(2, 1, AWAIT_LINE.length, 'Survived', { mutatorName: 'Statement mutation', replacement: ';' }),
    ]);
    assert.deepEqual(
      r.ignored.map((m) => [m.mutator, m.reason]),
      [['Boolean mutation', 'ConfigureAwait(false) to (true): no synchronization context in the API']],
    );
    assert.deepEqual(
      r.undetected.map((m) => m.mutator),
      ['Statement mutation'],
    );
    assert.equal(r.score, 0);
  });

  test('does not excuse a boolean flip that is not the ConfigureAwait argument', () => {
    const r = result([at(3, CODE.split('\n')[2].indexOf('false') + 1, 5, 'Survived')]);
    assert.equal(r.ignored.length, 0);
    assert.equal(r.undetected.length, 1);
  });

  test('does not excuse a different mutation of the ConfigureAwait argument', () => {
    const r = result([at(2, FALSE_AT, 5, 'Survived', { replacement: 'false' })]);
    assert.equal(r.ignored.length, 0);
  });

  test('leaves a flip a test killed as killed', () => {
    const r = result([at(2, FALSE_AT, 5, 'Killed')]);
    assert.equal(r.counts.killed, 1);
    assert.equal(r.ignored.length, 0);
  });

  // Each test below pins one check in excuseConfigureAwaitFlips: it fails when that check is removed.
  const onLine = (source, column, status = 'Survived', extra = {}) =>
    run({
      changed: { base: 'abcdef1234', files: { [FILE]: [[1, 1]] }, lineCount: 1 },
      reports: [{ files: { [FILE]: { source, mutants: [at(1, column, 5, status, extra)] } } }],
    });

  test('does not excuse a mutant that spans more than one line', () => {
    const r = result([
      {
        ...at(2, FALSE_AT, 5, 'Survived'),
        location: { start: { line: 2, column: FALSE_AT }, end: { line: 3, column: 5 } },
      },
    ]);
    assert.equal(r.ignored.length, 0);
    assert.equal(r.undetected.length, 1);
  });

  test('does not excuse a mutator other than Boolean mutation, even with replacement true', () => {
    const r = result([at(2, FALSE_AT, 5, 'Survived', { mutatorName: 'String mutation' })]);
    assert.equal(r.ignored.length, 0);
    assert.equal(r.undetected.length, 1);
  });

  test('does not excuse a false that follows ConfigureAwait( only later on the line', () => {
    const src = 'await x.ConfigureAwait(a).Foo(false);';
    const r = onLine(src, src.indexOf('false') + 1);
    assert.equal(r.ignored.length, 0);
    assert.equal(r.undetected.length, 1);
  });

  test('does not excuse a flip whose original text is not false', () => {
    const src = 'await x.ConfigureAwait(flag);';
    const r = onLine(src, src.indexOf('flag') + 1);
    assert.equal(r.ignored.length, 0);
    assert.equal(r.undetected.length, 1);
  });

  test('does not excuse the argument when a false only follows it later on the line', () => {
    const src = 'await x.ConfigureAwait(flag).Foo(false);';
    const r = onLine(src, src.indexOf('flag') + 1);
    assert.equal(r.ignored.length, 0);
    assert.equal(r.undetected.length, 1);
  });

  test('does not excuse an argument that merely starts with false', () => {
    const src = 'await x.ConfigureAwait(falsey);';
    const r = onLine(src, src.indexOf('falsey') + 1);
    assert.equal(r.ignored.length, 0);
    assert.equal(r.undetected.length, 1);
  });

  test('excuses the flip when ConfigureAwait( is followed by spaces before false', () => {
    const src = 'await x.ConfigureAwait( false);';
    const r = onLine(src, src.indexOf('false') + 1);
    assert.equal(r.ignored.length, 1);
  });
});

describe('PR summary', () => {
  test('keeps exactly 60000 characters and cuts at whole rows one character over', () => {
    const render = (padding) => run({ missing: ['first', 'last' + 'x'.repeat(padding)] });
    const padding = 60000 - render(0).markdown.length;
    const exact = render(padding);
    assert.equal(exact.markdown.length, 60000);
    assert.match(exact.markdown, /- `lastx/);
    assert.doesNotMatch(exact.markdown, /omitted/);
    const over = render(padding + 1);
    assert.ok(over.markdown.length <= 60000);
    assert.equal(over.fullMarkdown.length, 60001);
    assert.equal(exact.markdown, exact.fullMarkdown);
    assert.match(over.markdown, /incomplete and nothing was measured\.[\s\S]*### Not measured/);
    assert.match(over.markdown, /### Not measured\n\n- `first`\n\n1 row omitted/);
    assert.doesNotMatch(over.markdown, /lastx/);
    assert.match(over.markdown, /`mutation-report`/);
  });

  test('long lists show missing spans before survivors and count both in omissions', () => {
    const missing = Array.from({ length: 1000 }, (_, i) => 'src/' + 'x'.repeat(120) + '.ts:' + i);
    const result = run({ missing, testedLines: 1, reports: [report([mutant(2, 'Survived')])] });
    assert.ok(result.markdown.length <= 60000);
    assert.match(result.markdown, /## Mutation gate: FAIL[\s\S]*1 of 2 changed lines tested/);
    assert.match(
      result.markdown,
      /partly measured[\s\S]*below the 80% threshold[\s\S]*### Not measured/,
    );
    const shown = result.markdown.match(/^- `src\/.+?`$/gm);
    assert.ok(shown.length > 0 && shown.length < missing.length);
    assert.equal(shown.at(-1), '- `' + missing[shown.length - 1] + '`');
    assert.ok(result.markdown.includes(1001 - shown.length + ' rows omitted'));
    assert.match(result.fullMarkdown, /\.ts:999`[\s\S]*\| Survived \|/);
  });
});

describe('runner outcomes', () => {
  test('nothing to mutate passes and says so', () => {
    const result = run({ runner: 'none', changed: { base: 'abc', files: {}, lineCount: 0 } });
    assert.equal(result.pass, true);
    assert.match(result.markdown, /No changed source lines to mutate/);
  });

  test('over 400 is advice, with the measured score still decisive', () => {
    const result = run({
      changed: { ...changed([[1, 401]]), lineCount: 401 },
      reports: [report([mutant(2, 'Killed')])],
    });
    assert.equal(result.pass, true);
    assert.match(result.markdown, /split the pull request/i);
    assert.match(result.markdown, /401 of 401 changed lines tested.*1 of 1 known mutants tested/);
  });

  for (const runner of ['timeout', 'failed']) {
    test(runner + ' preserves finished reports and fails even at 100%', () => {
      const result = run({
        runner,
        reports: [report([mutant(2, 'Killed')])],
        missing: ['src/x.ts:3-3'],
        testedLines: 1,
      });
      assert.equal(result.pass, false);
      assert.equal(result.score, 100);
      assert.match(result.markdown, /partly measured/i);
      assert.match(result.markdown, /1 of 2 changed lines tested.*1 of 1 known mutants tested/);
      assert.match(result.markdown, /src\/x.ts:3-3/);
      assert.doesNotMatch(result.markdown, /nothing was measured/i);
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
    const row = result.markdown.split('\n').find((l) => l.startsWith('| `src/x.ts:2`'));
    assert.match(row, /`a '\\\|' b c`/);
  });

  test('puts the file path in a code span, so a name like @octocat cannot mention anyone', () => {
    const file = 'src/@octocat|x.ts';
    const result = run({
      changed: { base: 'abc', files: { [file]: [[2, 2]] }, lineCount: 1 },
      reports: [report([mutant(2, 'Survived')], file)],
    });
    assert.ok(result.markdown.includes('| `src/@octocat\\|x.ts:2` | `EqualityOperator` |'));
  });

  test('puts each surviving mutant on its line as an annotation', () => {
    const result = run({ reports: [report([mutant(3, 'NoCoverage', { replacement: '100%' })])] });
    assert.deepEqual(annotations(result), [
      '::warning file=src/x.ts,line=3,title=Mutant not killed::NoCoverage: EqualityOperator -> 100%25',
    ]);
  });
});

// Hash of mtg-client 536a8561 with the MtgEngine#975 patch, from "// The score counts"
// through EOF (LF) in tools/mutation/mutation-report.js. CI needs no sibling repo.
test('the shared report reader matches mtg-client#331 outside the API ConfigureAwait hook', () => {
  const source = require('node:fs').readFileSync(require.resolve('./mutation-report'), 'utf8');
  const shared = source.slice(source.indexOf('// The score counts')).replaceAll('\r\n', '\n')
    .replace('  excuseConfigureAwaitFlips(mutants, sources);\n', '')
    .replace(/\/\*\*\n \* `ConfigureAwait[\s\S]*?\n}\n\n/, '');
  assert.equal(require('node:crypto').createHash('sha256').update(shared).digest('hex'),
    '6c165f2887f54d080f4fcef7f8d42f39ce93aa9b8993fa4bbf5401042fa555fd');
});
