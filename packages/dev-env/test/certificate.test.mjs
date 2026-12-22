import test from "node:test";
import assert from "node:assert/strict";
import { evaluateCertificates, parseIdentities, parseToolReport, checkCertificate } from "../src/certificate.mjs";
import { X509Certificate } from "node:crypto";
import { DEV, OLD, OTHER, PLAIN } from "./certificates.fixture.mjs";
import { fakeRun, fail, reply, NOW, tempDir, write } from "./helpers.mjs";

const DAY = 86_400_000;
const cert = (o = {}) => ({ id: "A".repeat(40), notBefore: NOW - 100 * DAY, notAfter: NOW + 200 * DAY, localhost: true, hasKey: true, trust: "full", ...o });
const status = (...certs) => evaluateCertificates(certs, NOW).status;

test("certificate decisions", () => {
  assert.equal(status(cert()), "PASS");
  assert.equal(status(), "FAIL");
  assert.equal(status(cert({ trust: "none" })), "FAIL");
  assert.equal(status(cert({ trust: "partial" })), "WARN");
  assert.equal(status(cert({ trust: "unknown" })), "WARN");
  assert.equal(status(cert({ notAfter: NOW - DAY })), "FAIL");
  assert.equal(status(cert({ notAfter: NOW })), "FAIL");
  assert.equal(status(cert({ notBefore: NOW + DAY })), "FAIL");
  assert.equal(status(cert({ notAfter: NaN })), "FAIL");
  assert.equal(status(cert({ localhost: false })), "FAIL");
  assert.equal(status(cert({ hasKey: false })), "FAIL");
  assert.equal(status(cert({ notAfter: NOW + 10 * DAY })), "WARN");
});

test("the best certificate decides; an expired one beside it does not", () => {
  assert.equal(status(cert({ notAfter: NOW - DAY }), cert({ trust: "none" }), cert({ id: "B".repeat(40) })), "PASS");
});

test("T1, T2: only a certificate that is certainly trusted may start; an early expiry warning may", () => {
  const blocks = (c) => { const r = evaluateCertificates([c], NOW); return r.status === "FAIL" || r.blocksStart === true; };
  assert.deepEqual([cert(), cert({ notAfter: NOW + 10 * DAY })].map(blocks), [false, false]);
  for (const c of [{ trust: "none" }, { trust: "partial" }, { trust: "unknown" }, { notAfter: NOW - 1 }, { localhost: false }, { hasKey: false }, { outdated: true }]) assert.equal(blocks(cert(c)), true, JSON.stringify(c));
  assert.equal(evaluateCertificates([cert({ trust: "none" }), cert({ id: "B".repeat(40) })], NOW).fingerprint, "B".repeat(40));
});

test("remediation is a command for the developer, never HTTP", () => {
  const r = evaluateCertificates([cert({ trust: "none" })], NOW);
  assert.match(r.fix, /dotnet dev-certs https --trust/);
  assert.match(r.detail, /not trusted/);
});

test("macOS identity list: matching and valid sections", () => {
  const A = "A".repeat(40), B = "B".repeat(40);
  const text = `Policy: SSL (server)\n  Matching identities\n  1) ${A} "localhost" (CSSMERR_TP_NOT_TRUSTED)\n  2) ${B} "localhost"\n     2 identities found\n\n  Valid identities only\n  1) ${B} "localhost"\n     1 valid identities found\n`;
  const found = parseIdentities(text);
  assert.deepEqual([...found.matching], [A, B]);
  assert.deepEqual([...found.valid], [B]);
  assert.equal(parseIdentities("something else"), null);
});

test("Linux tool report", () => {
  const row = { Thumbprint: "A".repeat(40), X509SubjectAlternativeNameExtension: ["localhost"], ValidityNotBefore: "2026-03-31T14:25:07+03:00",
    ValidityNotAfter: "2027-03-31T14:25:07+03:00", IsHttpsDevelopmentCertificate: true, IsExportable: true, Version: 6, TrustLevel: "Full" };
  assert.equal(status(...parseToolReport(JSON.stringify([{ ...row, Version: 2 }]))), "FAIL");
  assert.equal(status(...parseToolReport(JSON.stringify([row]))), "PASS");
  assert.equal(status(...parseToolReport(JSON.stringify([{ ...row, TrustLevel: "None" }]))), "FAIL");
  assert.equal(status(...parseToolReport(JSON.stringify([{ ...row, TrustLevel: "Partial" }]))), "WARN");
  assert.equal(status(...parseToolReport(JSON.stringify([{ ...row, TrustLevel: "New" }]))), "WARN");
  assert.equal(status(...parseToolReport(JSON.stringify([{ ...row, IsHttpsDevelopmentCertificate: false }]))), "FAIL");
  assert.equal(status(...parseToolReport("[]")), "FAIL");
  assert.equal(parseToolReport("Usage: ..."), null);
  assert.equal(parseToolReport("{}"), null);
});

test("macOS: from the keychain's answers to the decision", async () => {
  const id = (pem) => new X509Certificate(pem).fingerprint.replaceAll(":", "");
  const list = (matching, valid) => reply(`Policy: SSL (server)\n  Matching identities\n${matching.map((m, i) => `  ${i + 1}) ${m} "localhost"\n`).join("")}\n  Valid identities only\n${valid.map((m, i) => `  ${i + 1}) ${m} "localhost"\n`).join("")}`);
  const now = Date.parse(new X509Certificate(DEV).validFrom) + DAY;
  const decide = (pem, matching, valid, at = now) => checkCertificate({ platform: "darwin", now: at, sdks: [],
    run: fakeRun({ "security find-certificate": reply(pem), "security find-identity": list(matching, valid) }).run });
  const dev = id(DEV), other = id(OTHER), plain = id(PLAIN), old = id(OLD);

  assert.equal((await decide(DEV, [dev], [dev])).status, "PASS");
  for (const [detail, ...args] of [
    [/not trusted/, DEV, [dev], []],
    [/not trusted/, DEV, [dev, plain], [plain]], // another identity's trust does not count
    [/older \.NET version/, OLD, [old], [old]],
    [/no usable private key/, DEV, [], []],
    [/does not cover localhost/, OTHER, [other], [other]],
    [/no valid \.NET development certificate/, PLAIN, [plain], [plain]],
    [/expired/, DEV, [dev], [dev], now + 400 * DAY],
    [/not valid yet/, DEV, [dev], [dev], now - 10 * DAY],
  ]) {
    const result = await decide(...args);
    assert.equal(result.status, "FAIL", String(detail));
    assert.match(result.detail, detail);
  }
  assert.equal((await decide(PLAIN + DEV, [plain, dev], [dev])).status, "PASS");
});

test("macOS: only the two read-only keychain queries run; no certificate is a FAIL, a broken query is a WARN", async () => {
  const f = fakeRun({ "security find-certificate": fail("failed", 44) });
  assert.equal((await checkCertificate({ platform: "darwin", run: f.run, now: NOW, sdks: [] })).status, "FAIL");
  assert.deepEqual(f.calls.map((c) => c.args[0]).sort(), ["find-certificate", "find-identity"]);
  assert.equal((await checkCertificate({ platform: "darwin", run: fakeRun({ "security": fail("timeout", null) }).run, now: NOW, sdks: [] })).status, "WARN");
  // `dotnet dev-certs https --check` leaves key material behind on macOS, so it is never recommended there.
  for (const security of [fail("timeout", null), fail("failed", 44)]) {
    assert.doesNotMatch((await checkCertificate({ platform: "darwin", run: fakeRun({ security }).run, now: NOW, sdks: [] })).fix, /dev-certs https --check/);
  }
});

test("Linux: the certificate tool runs directly, not through the SDK command that may create a certificate", async (t) => {
  const root = tempDir(t);
  write(root, "10.0.405/DotnetTools/dotnet-dev-certs/10.0.16/tools/net10.0/any/dotnet-dev-certs.dll");
  const f = fakeRun({ "dotnet": reply("[]") });
  assert.equal((await checkCertificate({ platform: "linux", run: f.run, now: NOW, sdks: [{ version: "10.0.405", dir: root }] })).status, "FAIL");
  assert.match(f.calls[0].args[0], /dotnet-dev-certs\.dll$/);
  assert.deepEqual(f.calls[0].args.slice(1), ["https", "--check-trust-machine-readable"]);
  assert.equal((await checkCertificate({ platform: "linux", run: f.run, now: NOW, sdks: [] })).status, "WARN");
});
