// The .NET HTTPS development certificate: present, valid, and trusted where that can be detected.
//
// macOS deliberately uses /usr/bin/security instead of `dotnet dev-certs --check`: that tool loads the private key into
// a temporary keychain file and can leave it behind; these queries read public data only. Elsewhere the tool is started
// directly from the SDK folder: it opens the certificate store (key included) in memory and is asked for a report only.
import { X509Certificate } from "node:crypto";
import { readdirSync } from "node:fs";
import { dirname, join } from "node:path";
import { lookAt } from "./safety.mjs";
import { SECURITY } from "./run.mjs";
import { pass, warn, fail } from "./report.mjs";

const LABEL = "HTTPS certificate";
const DAY = 86_400_000;
// DER of OID 1.3.6.1.4.1.311.84.1.1, the extension that marks an ASP.NET Core development certificate.
const MARKER = Buffer.from("060a2b060104018237540101", "hex");
const MINIMUM_VERSION = 4; // CertificateManager.CurrentMinimumAspNetCoreCertificateVersion in .NET 10; .NET 8 writes 2
const TRUST = "Run this once yourself: dotnet dev-certs https --trust (creates the certificate if there is none; the Doctor never changes certificates).";

export function evaluateCertificates(certificates, now) {
  if (certificates.length === 0) return fail(LABEL, "no valid .NET development certificate found (missing or expired)", TRUST);
  const judged = certificates.map((c) => judge(c, now));
  const rank = { PASS: 0, WARN: 1, FAIL: 2 };
  return judged.sort((a, b) => rank[a.status] - rank[b.status])[0];
}

/** For `pnpm dev`: only full trust may start. A warning about partial or undetermined trust carries `blocksStart`. */
const judge = (c, now) => ({ ...decide(c, now), fingerprint: c.id });

function decide(c, now) {
  if (!(now < c.notAfter)) return fail(LABEL, "the .NET development certificate has expired", TRUST);
  if (!(now >= c.notBefore)) return fail(LABEL, "the .NET development certificate is not valid yet", "Check this computer's date and time.");
  const until = new Date(c.notAfter).toISOString().slice(0, 10);
  if (!c.localhost) return fail(LABEL, "the .NET development certificate does not cover localhost", TRUST);
  if (!c.hasKey) return fail(LABEL, "the .NET development certificate has no usable private key", TRUST);
  if (c.outdated) return fail(LABEL, "the development certificate was made by an older .NET version, which .NET 10 does not accept", TRUST);
  if (c.trust === "none") return fail(LABEL, `valid until ${until}, but not trusted on this computer`, TRUST);
  if (c.trust === "partial") return { ...warn(LABEL, `valid until ${until}, but only some programs trust it`, `${TRUST} Then follow the hints it prints about OpenSSL and browser stores. Until then pnpm dev does not start.`), blocksStart: true };
  if (c.trust !== "full") return { ...warn(LABEL, `valid until ${until}; trust could not be determined`, "Check it yourself: dotnet dev-certs https --check --trust. Until it is certain, pnpm dev does not start."), blocksStart: true };
  if (c.notAfter - now < 30 * DAY) return warn(LABEL, `trusted, but expires on ${until}`, "Renew it before then with dotnet dev-certs (see the documentation).");
  return pass(LABEL, `valid until ${until} and trusted`);
}

/** The marker extension's version: the first byte of its value, after an optional "critical" flag. */
function markerVersion(der) {
  let at = der.indexOf(MARKER) + MARKER.length;
  if (der[at] === 0x01) at += 3;
  return der[at] === 0x04 && der[at + 1] === 1 ? der[at + 2] : 0;
}

/** `security find-identity`: fingerprints with a private key, and those macOS accepts for https://localhost. */
export function parseIdentities(text) {
  const [head, valid] = text.split("Valid identities only");
  if (valid === undefined || !head.includes("Matching identities")) return null;
  const ids = (part) => new Set([...part.matchAll(/^\s*\d+\)\s+([0-9A-F]{40})\b/gm)].map((m) => m[1]));
  return { matching: ids(head), valid: ids(valid) };
}

function parsePem(text, identities) {
  const found = [];
  for (const [pem] of text.matchAll(/-----BEGIN CERTIFICATE-----[\s\S]+?-----END CERTIFICATE-----/g)) {
    let x509;
    try { x509 = new X509Certificate(pem); } catch { continue; }
    if (!x509.raw.includes(MARKER)) continue;
    const id = x509.fingerprint.replaceAll(":", "");
    found.push({ id, notBefore: Date.parse(x509.validFrom), notAfter: Date.parse(x509.validTo),
      outdated: markerVersion(x509.raw) < MINIMUM_VERSION,
      localhost: x509.checkHost("localhost") !== undefined, hasKey: identities.matching.has(id), trust: identities.valid.has(id) ? "full" : "none" });
  }
  return found;
}

/** `dotnet-dev-certs https --check-trust-machine-readable` (SDK 10 and later). */
export function parseToolReport(text) {
  let rows;
  try { rows = JSON.parse(text); } catch { return null; }
  if (!Array.isArray(rows)) return null;
  return rows.filter((r) => r?.IsHttpsDevelopmentCertificate === true).map((r) => ({
    id: String(r.Thumbprint), notBefore: Date.parse(r.ValidityNotBefore), notAfter: Date.parse(r.ValidityNotAfter),
    outdated: r.Version < MINIMUM_VERSION,
    localhost: [r.X509SubjectAlternativeNameExtension].flat().includes("localhost"), hasKey: r.IsExportable === true,
    trust: { None: "none", Partial: "partial", Full: "full" }[r.TrustLevel] ?? "unknown",
  }));
}

function findTool(sdks) {
  for (const { dir, version } of sdks.filter((sdk) => Number(sdk.version.split(".")[0]) >= 10)) {
    const base = join(dir, version, "DotnetTools", "dotnet-dev-certs");
    try {
      const tool = readdirSync(base, { recursive: true }).find((path) => path.endsWith("/any/dotnet-dev-certs.dll"));
      if (tool) return join(base, tool);
    } catch { /* try the next SDK */ }
  }
  return null;
}

export async function checkCertificate({ platform, run, now, sdks }) {
  const unknown = { blocksStart: true, ...warn(LABEL, "the development certificate could not be checked", platform === "darwin"
    ? "Run the Doctor again, or look for a trusted \"localhost\" certificate in Keychain Access."
    : "Resolve a reported .NET SDK finding first, or check yourself: dotnet dev-certs https --check --trust") };
  if (platform === "darwin") {
    const [certificates, list] = await Promise.all([
      run(SECURITY, ["find-certificate", "-a", "-c", "localhost", "-p"]),
      run(SECURITY, ["find-identity", "-p", "ssl-server", "-s", "localhost"]),
    ]);
    if (certificates.code === 44) return evaluateCertificates([], now); // errSecItemNotFound
    const identities = list.ok ? parseIdentities(list.stdout) : null;
    return certificates.ok && identities ? evaluateCertificates(parsePem(certificates.stdout, identities), now) : unknown;
  }
  const tool = findTool(sdks);
  const reply = tool && await run("dotnet", [tool, "https", "--check-trust-machine-readable"]);
  const report = reply?.ok ? parseToolReport(reply.stdout) : null;
  return report ? evaluateCertificates(report, now) : unknown;
}

/**
 * Where .NET itself keeps the certificate with its key. `pnpm dev` lets the edge read this file in memory; nothing exports or copies
 * the key. The path is .NET's implementation detail: if it changes, the start stops here.
 * Returns { path } or { problem: [detail, fix] }; reads metadata only.
 */
export function certificateFile({ platform, home, fingerprint, uid }) {
  const path = platform === "darwin" ? join(home, ".aspnet/dev-certs/https", `aspnetcore-localhost-${fingerprint}.pfx`)
    : join(home, ".dotnet/corefx/cryptography/x509stores/my", `${fingerprint}.pfx`);
  const info = lookAt(path), directory = lookAt(dirname(path)), shown = dirname(path).replace(home, "~");
  if (!info || !directory) return { problem: ["the certificate is trusted, but its file was not found where .NET keeps it", TRUST] };
  if (!info.isFile() || !directory.isDirectory()) return { problem: [`the certificate's file or ${shown} is a link or not regular`, "Find out what changed it. Nothing was read."] };
  if (uid !== undefined && (info.uid !== uid || directory.uid !== uid)) return { problem: [`the certificate's file or ${shown} belongs to another user`, "Find out what changed it. Nothing was read."] };
  if ((directory.mode & 0o077) !== 0) return { problem: [`other users can open ${shown}, where the certificate's key is kept`, `Run: chmod 700 ${shown}`] };
  return { path };
}
