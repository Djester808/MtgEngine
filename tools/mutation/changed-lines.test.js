// Kept identical in MtgEngine and mtg-client (tools/mutation/).
//
//   node --test tools/mutation/

const { describe, test } = require('node:test');
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { parseDiff, mergeRanges, changedLines, inRanges } = require('./changed-lines');

describe('parseDiff', () => {
  test('takes the new side of each hunk, one line when the count is left out', () => {
    const diff = [
      'diff --git a/src/a.ts b/src/a.ts',
      '--- a/src/a.ts',
      '+++ b/src/a.ts',
      '@@ -3,2 +3,4 @@ export class A {',
      '@@ -20 +22 @@',
    ].join('\n');
    assert.deepEqual(parseDiff(diff), {
      'src/a.ts': [
        [3, 6],
        [22, 22],
      ],
    });
  });

  test('skips pure deletions and deleted files, which leave no line to mutate', () => {
    const diff = [
      '--- a/src/a.ts',
      '+++ b/src/a.ts',
      '@@ -5,3 +4,0 @@',
      '--- a/src/gone.ts',
      '+++ /dev/null',
      '@@ -1,9 +0,0 @@',
    ].join('\n');
    assert.deepEqual(parseDiff(diff), {});
  });

  test('merges hunks that touch or overlap into one range', () => {
    const diff = ['+++ b/x.cs', '@@ -1 +10,2 @@', '@@ -4 +12,3 @@', '@@ -9 +20 @@'].join('\n');
    assert.deepEqual(parseDiff(diff), {
      'x.cs': [
        [10, 14],
        [20, 20],
      ],
    });
  });
});

describe('mergeRanges', () => {
  test('keeps the outer range when one range sits inside another', () => {
    assert.deepEqual(
      mergeRanges([
        [3, 4],
        [2, 6],
      ]),
      [[2, 6]],
    );
  });
});

describe('inRanges', () => {
  test('is inclusive at both ends', () => {
    assert.equal(inRanges([[3, 5]], 3), true);
    assert.equal(inRanges([[3, 5]], 5), true);
    assert.equal(inRanges([[3, 5]], 2), false);
    assert.equal(inRanges([[3, 5]], 6), false);
  });
});

describe('changedLines', () => {
  function makeRepo(t) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'changed-lines-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const git = (...args) => execFileSync('git', args, { cwd: dir, encoding: 'utf8' }).trim();
    const write = (file, text) => {
      fs.mkdirSync(path.dirname(path.join(dir, file)), { recursive: true });
      fs.writeFileSync(path.join(dir, file), text);
    };
    const commit = (message) => {
      git('add', '-A');
      git('commit', '-q', '-m', message);
    };
    git('init', '-q', '-b', 'main');
    git('config', 'user.email', 'test@example.invalid');
    git('config', 'user.name', 'test');
    git('config', 'core.autocrlf', 'false');
    write('src/a.ts', 'one\ntwo\nthree\n');
    commit('base');
    return { dir, git, write, commit };
  }

  test('scopes a branch to its own lines, not lines its base gained later', (t) => {
    const { dir, git, write, commit } = makeRepo(t);
    git('checkout', '-q', '-b', 'feature');
    write('src/a.ts', 'one\nTWO\nthree\n');
    commit('feature edits line 2');
    git('checkout', '-q', 'main');
    write('src/a.ts', 'one\ntwo\nTHREE\n');
    commit('main edits line 3');
    git('checkout', '-q', 'feature');

    const result = changedLines({ base: 'main', include: /^src\//, exclude: null, cwd: dir });
    assert.deepEqual(result.files, { 'src/a.ts': [[2, 2]] });
    assert.equal(result.lineCount, 1);
  });

  test('counts uncommitted edits and applies include and exclude', (t) => {
    const { dir, write } = makeRepo(t);
    write('src/a.ts', 'one\ntwo\nthree\nfour\nfive\n');
    write('src/a.spec.ts', 'spec\n');
    write('docs/readme.md', 'doc\n');
    execFileSync('git', ['add', '-N', '.'], { cwd: dir });

    const result = changedLines({
      base: 'HEAD',
      include: /^src\/.*\.ts$/,
      exclude: /\.spec\.ts$/,
      cwd: dir,
    });
    assert.deepEqual(result.files, { 'src/a.ts': [[4, 5]] });
    assert.equal(result.lineCount, 2);
  });
});
