// F05-T03: which frame a full-page error/not-found boundary uses. Reads only the area segment of the
// path; never the workspace id or recipient token.
import assert from "node:assert/strict";
import { test } from "node:test";

import { surfaceOf } from "../lib/surface.ts";

test("the area segment selects the boundary frame", () => {
  assert.equal(surfaceOf("/tr/w/0f8fad5b-d9cb-469f-a165-70867728950e"), "business");
  assert.equal(surfaceOf("/en/r/kX9-synthetic-opaque-token-7Qm2"), "recipient");
  assert.equal(surfaceOf("/en/r/request"), "recipient");
  assert.equal(surfaceOf("/tr/ops"), "ops");
  assert.equal(surfaceOf("/tr/ops/jobs"), "ops");
});

test("anything else uses the neutral business frame (no navigation, no data)", () => {
  for (const p of ["/tr", "/en/e2e-fixtures/error", "", "/", "/de/r/x", "/tr/opsx", "/tr/rr"]) assert.equal(surfaceOf(p), "business", p);
});

test("route locale params: supported values pass, anything else is a not-found (never a cast)", async () => {
  const { localeParam } = await import("../lib/i18n/params.ts");
  assert.equal(localeParam("tr"), "tr");
  assert.equal(localeParam("en"), "en");
  for (const bad of ["de", "TR", "", "__proto__"]) {
    assert.throws(() => localeParam(bad), (e: unknown) => (e as { digest?: string }).digest === "NEXT_HTTP_ERROR_FALLBACK;404", bad);
  }
});
