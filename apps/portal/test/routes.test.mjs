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

test("business workspace routes without a session redirect to sign-in with only a safe return path (I02-T03)", async () => {
  const res = await get(`/en/w/${WS}`);
  assert.equal(res.status, 307);
  const location = new URL(res.headers.get("location") ?? "", BASE);
  assert.equal(location.origin, new URL(BASE).origin);
  assert.equal(location.pathname, "/en/login");
  assert.deepEqual([...location.searchParams.keys()], ["returnTo"]);
  assert.equal(location.searchParams.get("returnTo"), `/en/w/${WS}`);
  // A presented cookie the API no longer accepts says why (no API is configured here, so it cannot be verified:
  // that is "unavailable", never a redirect and never access).
  const unverifiable = await fetch(BASE + `/tr/w/${WS}`, { redirect: "manual", headers: { cookie: "__Host-dr-business=synthetic" } });
  assert.equal(unverifiable.status, 200);
  assert.match(await unverifiable.text(), /data-access-state="unavailable"/);
});

test("business workspace routes fail closed when the session cannot be verified and show no workspace data", async () => {
  const res = await fetch(BASE + `/tr/w/${WS}`, { redirect: "manual", headers: { cookie: "__Host-dr-business=synthetic" } });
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

// ------------------------------------------------------------------ F05-T03

const h1 = (html) => [...markup(html).matchAll(/<h1\b[^>]*>([\s\S]*?)<\/h1>/g)].map((m) => decode(m[1].replace(/<[^>]+>/g, "")).trim());
const decode = (s) => s.replace(/&#x27;|&#39;/g, "'").replace(/&amp;/g, "&").replace(/&quot;/g, '"');

test("'/' negotiates the locale: preference cookie, then Accept-Language, then en (307, no-store)", async () => {
  const cases = [
    [{ "accept-language": "tr-TR,tr;q=0.9" }, "/tr"],
    [{ "accept-language": "de-DE,de" }, "/en"],
    [{ cookie: "dr_locale=en", "accept-language": "tr" }, "/en"],
    [{ cookie: "dr_locale=xx", "accept-language": "tr" }, "/tr"],
    [{}, "/en"],
  ];
  for (const [headers, location] of cases) {
    const res = await fetch(BASE + "/?next=https://evil.example", { redirect: "manual", headers });
    assert.equal(res.status, 307, JSON.stringify(headers));
    assert.equal(res.headers.get("location"), location, JSON.stringify(headers));
    assert.match(res.headers.get("cache-control") ?? "", /no-store/);
  }
  // A spoofed Host / X-Forwarded-Host never ends up in the redirect target.
  const spoofed = await fetch(BASE + "/", { redirect: "manual", headers: { host: "evil.example", "x-forwarded-host": "evil.example" } });
  assert.equal(spoofed.status, 307);
  assert.doesNotMatch(spoofed.headers.get("location") ?? "", /evil/);
});

test("locale entry pages are localized, set <html lang> and offer the other language", async () => {
  for (const [locale, title, switchLang] of [["tr", "DocRelay portalı", "en"], ["en", "DocRelay portal", "tr"]]) {
    const res = await get(`/${locale}`);
    assert.equal(res.status, 200);
    const html = await res.text();
    assert.match(html, new RegExp(`<html lang="${locale}"`));
    assert.deepEqual(h1(html), [title]);
    assert.match(markup(html), new RegExp(`<button[^>]*data-locale-switch="${switchLang}"[^>]*lang="${switchLang}"|<button[^>]*lang="${switchLang}"[^>]*data-locale-switch="${switchLang}"`));
  }
});

test("unknown locale segments are a bilingual 404 and never redirect to a valid locale", async () => {
  for (const path of ["/de", "/de/w/0f8fad5b-d9cb-469f-a165-70867728950e", "/xx/ops", "/w/0f8fad5b-d9cb-469f-a165-70867728950e", "/TR/ops"]) {
    const res = await get(path);
    assert.equal(res.status, 404, path);
    assert.equal(res.headers.get("location"), null, path);
    const html = await res.text();
    const visible = markup(html);
    assert.match(visible, /Bu sayfa bulunamadı/, path);
    assert.match(decode(visible), /This page can't be found/, path);
    assert.match(html, /<html lang="en"/, path);
    assert.equal(h1(html).length, 1, `${path}: one h1`);
  }
});

// notFound() thrown by a guard before streaming: Next.js answers 404 with an empty HTML shell and
// renders the [locale]/not-found boundary in the browser (content asserted in e2e/errors.spec.ts).
test("not-found inside a locale is a 404 that echoes nothing and offers no retry", async () => {
  for (const locale of ["tr", "en"]) {
    const res = await get(`/${locale}/w/not-a-uuid`);
    assert.equal(res.status, 404);
    const html = await res.text();
    assert.doesNotMatch(markup(html), /not-a-uuid/);
    assert.doesNotMatch(markup(html), /data-error-boundary|Try again|Tekrar dene/, "a 404 is not a retryable error");
    assert.match(html, /noindex/);
  }
});

test("denied pages offer a language switch without echoing route data; token pages offer none", async () => {
  const session = { headers: { cookie: "__Host-dr-business=synthetic" } };
  for (const path of [`/tr/w/${WS}`, `/en/r/request`, `/tr/ops`]) {
    const html = await (await fetch(BASE + path, { redirect: "manual", ...session })).text();
    assert.match(markup(html), /<button[^>]*data-locale-switch=/, path);
  }
  const ws = await (await fetch(BASE + `/tr/w/${WS}`, { redirect: "manual", ...session })).text();
  assert.doesNotMatch(ws, new RegExp(`=\\s*"[^"]*${WS}`), "switch carries no workspace id");
  const token = await (await get(`/tr/r/${TOKEN}`)).text();
  assert.doesNotMatch(markup(token), /data-locale-switch/, "no switch on recipient token routes");
});

test("e2e error fixtures do not exist in a normal build", async () => {
  for (const path of ["/tr/e2e-fixtures/error", "/en/e2e-fixtures/error"]) assert.equal((await get(path)).status, 404, path);
});

test("static assets are served directly (the proxy does not touch them)", async () => {
  const html = await (await get("/en")).text();
  const css = html.match(/href="(\/_next\/static\/[^"]+\.css)"/)?.[1];
  assert.ok(css, "entry page links a stylesheet");
  const res = await get(css);
  assert.equal(res.status, 200);
  assert.match(res.headers.get("content-type") ?? "", /text\/css/);
});

test("the sign-in page is never cached or indexed, and an unsupported locale is the bilingual 404 (I02)", async () => {
  for (const locale of ["tr", "en"]) {
    const res = await get(`/${locale}/login`);
    assert.equal(res.status, 200, locale);
    assert.match(res.headers.get("cache-control") ?? "", /no-store/);
    assert.match(res.headers.get("x-robots-tag") ?? "", /noindex/);
    const html = await res.text();
    assert.match(html, /autocomplete="current-password"/i);
    assert.doesNotMatch(html, /forgot|unuttum/i, "no forgot-password link (owner decision Q10)");
  }
  const unsafe = await (await get(`/en/login?returnTo=${encodeURIComponent("https://evil.test/")}`)).text();
  // Next.js's own router state (inside <script>) records the requested URL; the page itself never renders it.
  assert.doesNotMatch(markup(unsafe), /evil\.test/, "an unsafe returnTo is never rendered into the page");
  assert.ok(!hrefs(unsafe).some((href) => href.includes("evil")), "no link carries it");
  const unsupported = await get("/de/login");
  assert.equal(unsupported.status, 404);
  assert.match(await unsupported.text(), /Bu sayfa bulunamad/);
});

test("account security (I04) is never cached; without a session it redirects to sign-in and returns there", async () => {
  for (const locale of ["tr", "en"]) {
    const res = await get(`/${locale}/account`);
    assert.equal(res.status, 307, locale);
    assert.match(res.headers.get("cache-control") ?? "", /no-store/);
    const location = new URL(res.headers.get("location") ?? "", BASE);
    assert.equal(location.pathname, `/${locale}/login`);
    assert.equal(location.searchParams.get("returnTo"), `/${locale}/account`);
  }
  assert.equal((await get("/de/account")).status, 404);
});
