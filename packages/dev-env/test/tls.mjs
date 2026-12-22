// A throwaway localhost certificate for the edge tests, made with openssl in a temporary directory. Never a committed key.
import { execFileSync } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { X509Certificate } from "node:crypto";
import { tempDir } from "./helpers.mjs";

export function makeCertificate(t) {
  const dir = tempDir(t), at = (name) => join(dir, name);
  writeFileSync(at("c.cnf"), "[req]\ndistinguished_name=dn\nx509_extensions=v3\nprompt=no\n[dn]\nCN=localhost\n[v3]\nsubjectAltName=DNS:localhost\nbasicConstraints=critical,CA:FALSE\n");
  execFileSync("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", at("k"), "-out", at("c"), "-days", "2", "-config", at("c.cnf")], { stdio: "ignore" });
  execFileSync("openssl", ["pkcs12", "-export", "-inkey", at("k"), "-in", at("c"), "-out", at("p"), "-passout", "pass:", "-keypbe", "AES-256-CBC", "-certpbe", "AES-256-CBC"], { stdio: "ignore" });
  const cert = readFileSync(at("c"), "utf8");
  return { pfxPath: at("p"), pfx: readFileSync(at("p")), cert, fingerprint: new X509Certificate(cert).fingerprint.replaceAll(":", "") };
}
