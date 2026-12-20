// I04-T02: the authenticator QR code is built from the library's module matrix only (D3), and the setup key is read
// from the otpauth URI. Synthetic secret (RFC 6238 test key); nothing is printed.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import qrcode from "qrcode-generator";

import { qrModules, setupKey } from "../lib/account/authenticator.ts";

const URI = "otpauth://totp/DocRelay:owner%40example.test?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=DocRelay&algorithm=SHA1&digits=6&period=30";

test("the module matrix is the library's own, square and deterministic", () => {
  const first = qrModules(URI);
  const again = qrModules(URI);
  assert.deepEqual(first, again);
  const reference = qrcode(0, "M");
  reference.addData(URI, "Byte");
  reference.make();
  assert.equal(first.size, reference.getModuleCount());
  for (const [row, column] of first.dark) assert.ok(reference.isDark(row, column));
  let dark = 0;
  for (let row = 0; row < first.size; row += 1) for (let column = 0; column < first.size; column += 1) if (reference.isDark(row, column)) dark += 1;
  assert.equal(first.dark.length, dark);
  assert.ok(first.size >= 21);
});

test("the QR component and its helper never use markup strings, data or blob URLs, or the library's tag builders", () => {
  const source = ["../components/account/QrCode.tsx", "../lib/account/authenticator.ts"]
    .map((path) => readFileSync(new URL(path, import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, ""))
    .join("\n");
  for (const forbidden of ["dangerouslySetInnerHTML", "createSvgTag", "createImgTag", "createDataURL", "createTableTag", "data:", "createObjectURL", "innerHTML"]) {
    assert.ok(!source.includes(forbidden), forbidden);
  }
});

test("the setup key is the URI's secret, upper-case in groups of four; anything else has none", () => {
  assert.equal(setupKey(URI), "GEZD GNBV GY3T QOJQ GEZD GNBV GY3T QOJQ");
  assert.equal(setupKey("otpauth://totp/x?secret=jbswy3dpehpk3pxp"), "JBSW Y3DP EHPK 3PXP");
  assert.equal(setupKey("otpauth://totp/x?issuer=DocRelay"), null);
  assert.equal(setupKey("otpauth://totp/x?secret=<script>"), null);
  assert.equal(setupKey("not a uri"), null);
});
