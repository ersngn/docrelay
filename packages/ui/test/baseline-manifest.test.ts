// Baseline manifest preflight (visual/matrix.ts): expected names come from the Storybook index and the
// approved matrix, never from a hard-coded count.
import assert from "node:assert/strict";
import { test } from "node:test";

import { checkBaselines, expectedSnapshots, LOCALES, snapshotName, THEMES, WIDTHS, type StorybookIndex } from "../visual/matrix.ts";

const index: StorybookIndex = {
  entries: {
    "a--matrix": { id: "a--matrix", type: "story", title: "A", name: "Matrix" },
    "a--keys": { id: "a--keys", type: "story", title: "A", name: "Keys", tags: ["no-visual"] },
    "b--matrix": { id: "b--matrix", type: "story", title: "B", name: "Matrix" },
    "a--docs": { id: "a--docs", type: "docs", title: "A", name: "Docs" },
  },
};

const perStory = THEMES.length * LOCALES.length * WIDTHS.length;
const all = [...expectedSnapshots(index).keys()];

test("the approved matrix is 2 themes x 2 locales x 320/390/768/1440", () => {
  assert.deepEqual([THEMES, LOCALES, WIDTHS], [["light", "dark"], ["tr", "en"], [320, 390, 768, 1440]]);
});

test("expected names cover every visual story x theme x locale x width and skip no-visual/docs", () => {
  assert.equal(all.length, 2 * perStory);
  assert.ok(all.includes(snapshotName("a--matrix", "dark", "en", 390)));
  assert.ok(!all.some((n) => n.startsWith("a--keys")));
});

test("a complete set passes", () => {
  const r = checkBaselines(index, all);
  assert.equal(r.ok, true);
  assert.deepEqual([r.missing, r.orphaned, r.malformed, r.incompleteStories], [[], [], [], []]);
});

test("missing, orphaned and malformed files are each reported with affected stories", () => {
  const files = all.filter((n) => !n.startsWith("b--matrix")).concat(["gone--matrix--light-tr-320.png", "Bad Name.png", "a--matrix--light-de-320.png"]);
  const r = checkBaselines(index, files);
  assert.equal(r.ok, false);
  assert.equal(r.missing.length, perStory);
  assert.deepEqual(r.orphaned, ["gone--matrix--light-tr-320.png"]);
  assert.deepEqual(r.malformed.sort(), ["Bad Name.png", "a--matrix--light-de-320.png"]);
  assert.deepEqual(r.incompleteStories, [{ story: "B / Matrix", id: "b--matrix", missing: perStory, of: perStory }]);
});

test("a partly covered story is reported as incomplete", () => {
  const r = checkBaselines(index, all.filter((n) => n !== snapshotName("a--matrix", "light", "tr", 768)));
  assert.deepEqual(r.incompleteStories, [{ story: "A / Matrix", id: "a--matrix", missing: 1, of: perStory }]);
});
