// Path-boundary tests for the visual-test static server (visual/serve-static.mjs).
import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { request } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, before, test } from "node:test";

import { createStaticServer, isInside } from "../visual/serve-static.mjs";

let base;
let root;
let server;
let port;

before(async () => {
  base = mkdtempSync(join(tmpdir(), "docrelay-serve-static-"));
  root = join(base, "storybook-static");
  mkdirSync(join(root, "assets"), { recursive: true });
  writeFileSync(join(root, "index.json"), '{"ok":true}');
  writeFileSync(join(root, "index.html"), "<p>root</p>");
  writeFileSync(join(root, "assets", "app.js"), "export {};");
  // A sibling whose name starts with the root's name (the startsWith() bypass) and an outside file.
  mkdirSync(join(base, "storybook-static-private"));
  writeFileSync(join(base, "storybook-static-private", "secret.txt"), "synthetic-secret");
  writeFileSync(join(base, "outside.txt"), "synthetic-outside");
  symlinkSync(join(base, "outside.txt"), join(root, "link-out.txt"));
  server = createStaticServer(root);
  await new Promise((done) => server.listen(0, "127.0.0.1", done));
  port = server.address().port;
});

after(() => {
  server.close();
  rmSync(base, { recursive: true, force: true });
});

/** Sends the raw path unchanged (fetch/URL would normalise it before sending). */
function get(path) {
  return new Promise((done, fail) => {
    const req = request({ host: "127.0.0.1", port, path, method: "GET" }, (res) => {
      let body = "";
      res.on("data", (c) => (body += c));
      res.on("end", () => done({ status: res.statusCode, body }));
    });
    req.on("error", fail);
    req.end();
  });
}

test("serves permitted static content", async () => {
  assert.deepEqual(await get("/index.json"), { status: 200, body: '{"ok":true}' });
  assert.equal((await get("/assets/app.js")).status, 200);
  assert.equal((await get("/")).body, "<p>root</p>");
  assert.equal((await get("/missing.js")).status, 404);
});

test("refuses encoded traversal into a sibling sharing the root's name prefix", async () => {
  for (const path of [
    "/%2e%2e%2fstorybook-static-private/secret.txt",
    "/%2E%2E%2Fstorybook-static-private%2Fsecret.txt",
    "/..%2fstorybook-static-private/secret.txt",
    "/assets/%2e%2e%2f%2e%2e%2fstorybook-static-private/secret.txt",
  ]) {
    const res = await get(path);
    assert.equal(res.status, 403, path);
    assert.doesNotMatch(res.body, /synthetic-secret/, path);
  }
});

test("refuses encoded traversal to a parent file and symlinks that leave the root", async () => {
  // "/%2e%2e/" is a dot segment the URL parser normalises to "/", so it resolves inside the root (404).
  for (const [path, status] of [["/%2e%2e%2foutside.txt", 403], ["/%2e%2e/outside.txt", 404], ["/link-out.txt", 403]]) {
    const res = await get(path);
    assert.equal(res.status, status, path);
    assert.doesNotMatch(res.body, /synthetic-outside/, path);
  }
});

test("rejects malformed percent-encoding and NUL bytes with 400", async () => {
  for (const path of ["/%E0%A4%A", "/%zz", "/index.json%00.png"]) {
    assert.equal((await get(path)).status, 400, path);
  }
});

test("isInside uses a path boundary, not a string prefix", () => {
  assert.equal(isInside("/srv/storybook-static", "/srv/storybook-static/a.js"), true);
  assert.equal(isInside("/srv/storybook-static", "/srv/storybook-static"), true);
  assert.equal(isInside("/srv/storybook-static", "/srv/storybook-static-private/a.js"), false);
  assert.equal(isInside("/srv/storybook-static", "/srv/other"), false);
  assert.equal(isInside("/srv/storybook-static", "/srv/storybook-static/..foo/a.js"), true);
});
