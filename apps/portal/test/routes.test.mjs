// F05-T02: runs after `next build` against the real production server (`next start`), with the
// production guard ports (unconfigured until Identity/Access/Platform exist): every guarded route
// must fail closed and leak nothing. No fixtures or development identities are involved.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { createRequire } from "node:module";
import { after, before, test } from "node:test";
import { fileURLToPath } from "node:url";

const cwd = fileURLToPath(new URL("..", import.meta.url));
const require = createRequire(import.meta.url);
const PORT = 3107;
const BASE = `http://127.0.0.1:${PORT}`;
const WS = "0f8fad5b-d9cb-469f-a165-70867728950e";
const TOKEN = "kX9-synthetic-opaque-token-7Qm2"; // synthetic, never a real link
let server;

before(async () => {
  assert.ok(existsSync(new URL("../.next/BUILD_ID", import.meta.url)), "run `pnpm build` before `pnpm test`");
  const nextBin = require.resolve("next/dist/bin/next");
  server = spawn(process.execPath, [nextBin, "start", "-p", String(PORT), "-H", "127.0.0.1"], { cwd, stdio: "ignore" });
  for (let i = 0; i < 100; i++) {
    try {
      await fetch(BASE + "/tr/ops", { redirect: "manual" });
      return;
    } catch {
      await new Promise((r) => setTimeout(r, 200));
    }
  }
  throw new Error("next start did not come up");
});

after(() => server?.kill());

const get = (path) => fetch(BASE + path, { redirect: "manual" });
/** Visible markup only (drops scripts and the RSC payload). */
const markup = (html) => html.replace(/<script[\s\S]*?<\/script>/g, "");
const hrefs = (html) => [...markup(html).matchAll(/\shref="([^"]*)"/g)].map((m) => m[1]);

test("locale prefixes set <html lang>; unknown locales are 404", async () => {
  for (const [locale, lang] of [["tr", "tr"], ["en", "en"]]) {
    const res = await get(`/${locale}/ops`);
    assert.equal(res.status, 200);
    assert.match(await res.text(), new RegExp(`<html lang="${lang}"`));
  }
  assert.equal((await get(`/de/w/${WS}`)).status, 404);
  assert.equal((await get(`/xx/ops`)).status, 404);
});

test("business workspace routes fail closed without verified identity and show no workspace data", async () => {
  const res = await get(`/tr/w/${WS}`);
  assert.equal(res.status, 200);
  assert.match(res.headers.get("cache-control") ?? "", /no-store/);
  const html = await res.text();
  assert.match(html, /data-access-state="unavailable"/);
  const visible = markup(html);
  assert.equal((visible.match(/<h1\b/g) ?? []).length, 1, "the access state is the page's single h1");
  assert.match(visible, /<main\b/);
  assert.doesNotMatch(visible, /<nav\b/, "no navigation is rendered for a denied request");
  assert.doesNotMatch(visible, new RegExp(WS), "the workspace id is not echoed into the page");
  assert.doesNotMatch(html, new RegExp(`=\\s*"[^"]*${WS}`), "no attribute value carries the workspace id");
});

test("malformed or traversal workspace ids are 404 before any lookup", async () => {
  for (const id of ["ws_1", "not-a-uuid", `${WS}x`, "..%2Fops"]) {
    assert.equal((await get(`/tr/w/${id}`)).status, 404, id);
  }
});

test("recipient bootstrap route never puts the token into links, forms or navigation", async () => {
  const res = await get(`/tr/r/${TOKEN}`);
  assert.equal(res.status, 200);
  assert.match(res.headers.get("cache-control") ?? "", /no-store/);
  assert.equal(res.headers.get("referrer-policy"), "no-referrer");
  const html = await res.text();
  const visible = markup(html);
  assert.ok(!hrefs(html).some((h) => h.includes(TOKEN)), "no href carries the token");
  // Raw HTML, scripts included: no attribute (href, src, action, data-*, …) carries the token.
  assert.doesNotMatch(html, new RegExp(`=\\s*"[^"]*${TOKEN}`), "no attribute value carries the token");
  assert.doesNotMatch(visible, new RegExp(TOKEN), "the token is not rendered");
  assert.doesNotMatch(visible, /<nav\b/);
});

test("recipient session area fails closed and shows no organisation before authorization", async () => {
  const res = await get(`/en/r/request`);
  assert.equal(res.status, 200);
  assert.match(res.headers.get("cache-control") ?? "", /no-store/);
  const html = await res.text();
  assert.match(html, /data-access-state="unavailable"/);
  assert.doesNotMatch(markup(html), /<nav\b/);
});

test("ops area fails closed and never links to tenant workspaces or recipient routes", async () => {
  const res = await get(`/en/ops`);
  assert.match(res.headers.get("cache-control") ?? "", /no-store/);
  const html = await res.text();
  assert.match(html, /data-access-state="unavailable"/);
  assert.ok(!hrefs(html).some((h) => /\/w\/|\/r\//.test(h)), "no tenant or recipient links");
});

test("guarded pages are never indexed", async () => {
  for (const path of [`/tr/w/${WS}`, `/tr/r/request`, `/tr/ops`]) {
    assert.equal((await get(path)).headers.get("x-robots-tag"), "noindex, nofollow", path);
  }
});
