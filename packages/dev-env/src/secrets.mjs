// The generated secrets, the SCRAM verifiers of the role passwords, and the derived file each process needs.
import { createHash, createHmac, pbkdf2Sync, randomBytes, timingSafeEqual } from "node:crypto";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { makeDirectory, writeNew } from "./write.mjs";

export const ROLES = ["migrator", "app", "scheduler", "control", "mailer"];
const PASSWORD = /^[0-9a-f]{48}$/;

export const generateSecrets = () => ({
  postgresAdmin: randomBytes(24).toString("hex"),
  roles: Object.fromEntries(ROLES.map((role) => [role, randomBytes(24).toString("hex")])),
  verificationKey: randomBytes(32).toString("base64"),
});

/** The saved secrets, or null when the file is not exactly what generateSecrets wrote. */
export function readSecrets(state) {
  try {
    const s = JSON.parse(readFileSync(join(state, "secrets.json"), "utf8"));
    const ok = PASSWORD.test(s.postgresAdmin) && ROLES.every((role) => PASSWORD.test(s.roles[role])) && Buffer.from(s.verificationKey, "base64").length === 32;
    return ok ? s : null;
  } catch { return null; }
}

export const secretValues = (s) => [s.postgresAdmin, ...ROLES.map((role) => s.roles[role]), s.verificationKey];

const hmac = (key, data) => createHmac("sha256", key).update(data).digest();

/** PostgreSQL's stored form of a password; bootstrap-roles.sql accepts it, so plaintext never reaches the server. */
export function scramVerifier(password, salt = randomBytes(16), iterations = 4096) {
  const salted = pbkdf2Sync(password, salt, iterations, 32, "sha256");
  const stored = createHash("sha256").update(hmac(salted, "Client Key")).digest("base64");
  return `SCRAM-SHA-256$${iterations}:${salt.toString("base64")}$${stored}:${hmac(salted, "Server Key").toString("base64")}`;
}

export function matchesVerifier(password, verifier) {
  const [, iterations, salt] = /^SCRAM-SHA-256\$(\d{1,7}):([A-Za-z0-9+/=]+)\$/.exec(verifier ?? "") ?? [];
  if (!salt) return false;
  const expected = Buffer.from(scramVerifier(password, Buffer.from(salt, "base64"), Number(iterations))), actual = Buffer.from(verifier);
  return expected.length === actual.length && timingSafeEqual(expected, actual);
}

const userSecretsId = (root, host) => {
  const id = /<UserSecretsId>([A-Za-z0-9-]{8,80})<\/UserSecretsId>/.exec(readFileSync(join(root, `src/Hosts/DocRelay.${host}/DocRelay.${host}.csproj`), "utf8"))?.[1];
  if (!id) throw new Error(`UserSecretsId of ${host} not found.`);
  return id;
};

/**
 * Writes the configuration files of one run. A process gets only its own passwords; none is passed as an argument or
 * environment variable.
 */
export function writeConfiguration({ directory, root, secrets, instance, instanceId, settings }) {
  makeDirectory(directory);
  const { ports } = instance;
  writeNew(join(directory, "compose.env"), Object.entries({
    DOCRELAY_PG_ADMIN_PASSWORD: secrets.postgresAdmin, DOCRELAY_PG_PORT: ports.postgres, DOCRELAY_SMTP_PORT: ports.smtp, DOCRELAY_MAILPIT_PORT: ports.mailpit,
    DOCRELAY_DEV_VOLUME: instance.volume, DOCRELAY_DEV_INSTANCE: instanceId,
  }).map(([name, value]) => `${name}=${value}\n`).join(""));
  const passwords = (file, roles) => writeNew(join(directory, file), roles.map((role) => `127.0.0.1:${ports.postgres}:docrelay:docrelay_${role}:${secrets.roles[role]}\n`).join(""));
  passwords("migrator.pgpass", ["migrator"]);
  passwords("api.pgpass", ["control", "app"]);
  passwords("worker.pgpass", ["app", "scheduler", "mailer"]);
  for (const [host, values] of Object.entries(settings)) {
    // .NET looks for user secrets below APPDATA first; every host gets its own folder, so shared user secrets are not read.
    let path = join(directory, host.toLowerCase());
    makeDirectory(path);
    for (const part of ["Microsoft", "UserSecrets", userSecretsId(root, host)]) { path = join(path, part); makeDirectory(path); }
    writeNew(join(path, "secrets.json"), JSON.stringify(values, null, 2));
  }
}
