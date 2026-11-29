// Guards the component library against a second token system or unapproved colours. shadcn/ui
// components are copied and then adapted to the dr-* utilities from @docrelay/design-tokens.
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../", import.meta.url));
const read = (p) => readFileSync(join(root, p), "utf8");

function sources(dir) {
  return readdirSync(join(root, dir), { withFileTypes: true }).flatMap((e) =>
    e.isDirectory() ? sources(join(dir, e.name)) : /\.(tsx?|css)$/.test(e.name) ? [join(dir, e.name)] : [],
  );
}

const SHADCN_VARIABLES = /--(background|foreground|card|popover|primary|secondary|muted|accent|destructive|border|input|ring|chart-\d|sidebar)[\w-]*\s*:/;
// Tailwind palette colours and shadcn semantic colour utilities are not approved tokens.
const PALETTE = /\b(?:bg|text|border|ring|outline|fill|stroke|from|to|via|shadow|divide|placeholder|decoration|caret|accent)-(?:slate|gray|zinc|neutral|stone|red|orange|amber|yellow|lime|green|emerald|teal|cyan|sky|blue|indigo|violet|purple|fuchsia|pink|rose|black|white|primary|secondary|muted|accent|destructive|background|foreground|card|popover|input|ring)(?:-|\b)/;
const LITERAL = /#[0-9a-fA-F]{3,8}\b|\b(?:rgb|rgba|hsl|hsla|oklch|oklab)\(/;

test("styles.css imports the approved token theme and defines no shadcn variables", () => {
  const css = read("src/styles.css");
  assert.match(css, /@import "@docrelay\/design-tokens\/theme\.css";/);
  assert.doesNotMatch(css, SHADCN_VARIABLES);
  assert.doesNotMatch(css.replace(/\/\*[\s\S]*?\*\//g, ""), LITERAL);
});

test("components use only dr-* colour utilities and no colour literals", () => {
  for (const file of sources("src").filter((f) => f.endsWith(".tsx") || f.endsWith(".ts"))) {
    const text = read(file);
    assert.doesNotMatch(text, PALETTE, `${file}: use dr-* token utilities`);
    assert.doesNotMatch(text, LITERAL, `${file}: no colour literals`);
  }
});

test("shadcn configuration adds no external registries", () => {
  const config = JSON.parse(read("components.json"));
  assert.deepEqual(config.registries, {});
  assert.equal(config.tailwind.css, "src/styles.css");
});
