//   node --test tools/mutation/gate.test.js

const { test } = require('node:test');
const assert = require('node:assert/strict');
const { characterSpans, byProject } = require('./gate');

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
