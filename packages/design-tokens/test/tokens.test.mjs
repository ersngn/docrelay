// Guards the shared token package against drift from the approved design sources in docs/design.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const pkg = (p) => fileURLToPath(new URL(`../${p}`, import.meta.url));
const docs = (p) => fileURLToPath(new URL(`../../../docs/design/${p}`, import.meta.url));
const read = (path) => readFileSync(path, "utf8");

/** Returns custom properties declared inside the first block matching `selector`. */
function declarations(css, selector) {
  const start = css.indexOf(selector);
  assert.notEqual(start, -1, `selector ${selector} missing`);
  const body = css.slice(css.indexOf("{", start) + 1, css.indexOf("}", start));
  return new Map([...body.matchAll(/(--dr-[\w-]+)\s*:\s*([^;]+);/g)].map((m) => [m[1], m[2].trim()]));
}

test("tokens.css is identical to docs/design/tokens.css", () => {
  assert.equal(read(pkg("tokens.css")), read(docs("tokens.css")));
});

test("tokens.json is identical to docs/design/tokens.json", () => {
  assert.deepEqual(JSON.parse(read(pkg("tokens.json"))), JSON.parse(read(docs("tokens.json"))));
});

test("theme.css equals docs/design/tailwind.css without the tailwindcss import", () => {
  const expected = read(docs("tailwind.css")).replace('@import "tailwindcss";\n', "");
  assert.equal(read(pkg("theme.css")), expected);
  assert.doesNotMatch(read(pkg("theme.css")), /@import "tailwindcss"/);
});

test("approved brand constraints are preserved (Relay Blue #2459D9, Inter)", () => {
  const light = declarations(read(pkg("tokens.css")), ':root, [data-theme="light"]');
  assert.equal(light.get("--dr-brand-relay-blue"), "#2459D9");
  assert.equal(light.get("--dr-primary"), "#2459D9");
  assert.match(light.get("--dr-font"), /^Inter\b/);
});

test("every dark colour token overrides an existing light token", () => {
  const css = read(pkg("tokens.css"));
  const light = declarations(css, ':root, [data-theme="light"]');
  const dark = declarations(css, '[data-theme="dark"]');
  const orphans = [...dark.keys()].filter((name) => !light.has(name));
  assert.deepEqual(orphans, []);
  const json = JSON.parse(read(pkg("tokens.json")));
  assert.deepEqual(Object.keys(json.themes.dark).sort(), Object.keys(json.themes.light).sort());
});
