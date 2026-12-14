// The lines a change adds or edits, per source file: the scope of the mutation gate.
//
// Kept identical in MtgEngine and mtg-client (tools/mutation/). Only gate.js differs between
// the two repos, because Stryker.NET and StrykerJS are told about a span in different units.
//
// A deleted line has no mutant, so only the new side of each hunk counts. A file the change
// renames keeps its new path. The diff runs against the working tree, so a local run sees
// uncommitted edits too; in CI the working tree is the commit under test.

const { execFileSync } = require('node:child_process');

/**
 * Parse `git diff --unified=0` output into { path: [[firstLine, lastLine], ...] }.
 * Ranges are 1-based, inclusive, sorted, and adjacent ranges are merged.
 */
function parseDiff(text) {
  const files = {};
  let current = null;
  for (const line of text.split('\n')) {
    // A deleted file's target is /dev/null, and its only hunk adds nothing (`+0,0`).
    if (line.startsWith('+++ ')) {
      current = line.slice(4).trim().replace(/^b\//, '');
      continue;
    }
    const hunk = current && /^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/.exec(line);
    if (!hunk) continue;
    const start = Number(hunk[1]);
    const count = hunk[2] === undefined ? 1 : Number(hunk[2]);
    if (count === 0) continue;
    (files[current] ||= []).push([start, start + count - 1]);
  }
  for (const path of Object.keys(files)) files[path] = mergeRanges(files[path]);
  return files;
}

function mergeRanges(ranges) {
  const sorted = [...ranges].sort((a, b) => a[0] - b[0]);
  const merged = [];
  for (const [start, end] of sorted) {
    const last = merged[merged.length - 1];
    if (last && start <= last[1] + 1) last[1] = Math.max(last[1], end);
    else merged.push([start, end]);
  }
  return merged;
}

/** Keep the files that match `include` and do not match `exclude` (both RegExp or null). */
function filterFiles(files, include, exclude) {
  const kept = {};
  for (const [path, ranges] of Object.entries(files)) {
    if (include && !include.test(path)) continue;
    if (exclude && exclude.test(path)) continue;
    kept[path] = ranges;
  }
  return kept;
}

function countLines(files) {
  let total = 0;
  for (const ranges of Object.values(files)) {
    for (const [start, end] of ranges) total += end - start + 1;
  }
  return total;
}

/**
 * The changed source lines between `base` and the working tree.
 * `base` is diffed from its merge base with HEAD, so a branch that is behind master is not
 * charged with master's newer lines.
 */
function changedLines({ base, include, exclude, cwd = process.cwd() }) {
  const git = (...args) =>
    execFileSync('git', args, { cwd, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  const mergeBase = git('merge-base', base, 'HEAD').trim();
  const diff = git('diff', '--unified=0', '--no-color', '--diff-filter=AMR', mergeBase, '--');
  const files = filterFiles(parseDiff(diff), include, exclude);
  return { base: mergeBase, files, lineCount: countLines(files) };
}

/** Whether `line` (1-based) falls inside one of `ranges`. */
function inRanges(ranges, line) {
  return ranges.some(([start, end]) => line >= start && line <= end);
}

module.exports = { parseDiff, mergeRanges, filterFiles, countLines, changedLines, inRanges };
