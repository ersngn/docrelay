// Roles, credentials, migrations and sessions of the environment's database. Never sets a password on an existing database.
import { createHash } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { Stop } from "./failure.mjs";
import { matchesVerifier, ROLES, scramVerifier } from "./secrets.mjs";
import { GUIDE } from "./settings.mjs";

const RECOVERY = `Nothing was changed. See "Recovery" in ${GUIDE}.`;
export const bootstrapScript = (root) => readFileSync(join(root, "infra/db/bootstrap-roles.sql"), "utf8");
export const sha256 = (text) => createHash("sha256").update(text).digest("hex");

/** First setup: creates the roles with the saved passwords, sent as SCRAM verifiers. */
export async function createRoles(db, root, secrets) {
  const settings = ROLES.map((role) => `SET docrelay.${role}_password = '${scramVerifier(secrets.roles[role])}';`).join("\n");
  await db.sql(`${settings}\n${bootstrapScript(root)}`);
}

/** A changed script runs again without passwords: it repairs attributes and leaves every password as it is. */
export const repeatBootstrap = (db, root) => db.sql(bootstrapScript(root));

/** Compares the saved passwords with PostgreSQL's verifiers. No login, no password sent. */
export async function verifyRoles(db, secrets, { onlyExisting = false } = {}) {
  const rows = await db.sql(`SELECT rolname, coalesce(rolpassword, ''), rolcanlogin AND NOT (rolsuper OR rolbypassrls OR rolcreaterole OR rolcreatedb OR rolreplication)
    FROM pg_catalog.pg_authid WHERE rolname IN (${ROLES.map((role) => `'docrelay_${role}'`).join(", ")});`);
  const found = new Map(rows.map(([name, verifier, restricted]) => [name, { verifier, restricted: restricted === "t" }]));
  for (const role of ROLES) {
    const row = found.get(`docrelay_${role}`);
    if (!row && onlyExisting) continue; // a newer role script adds it; checked again afterwards
    if (!row) throw new Stop(`The database has no role docrelay_${role}.`, RECOVERY);
    if (!row.verifier) throw new Stop(`The database role docrelay_${role} has no password yet.`, RECOVERY);
    if (!matchesVerifier(secrets.roles[role], row.verifier)) throw new Stop(`The saved password of docrelay_${role} is not the one in the database.`, RECOVERY);
    if (!row.restricted) throw new Stop(`The database role docrelay_${role} has more rights than it should.`, RECOVERY);
  }
}

/** The number of queued emails; their key must exist. A table that does not exist yet counts as empty. */
export async function outboundMessages(db) {
  const [[exists]] = await db.sql("SELECT to_regclass('identity.outbound_messages') IS NOT NULL;");
  return exists === "t" ? Number((await db.sql("SELECT count(*) FROM identity.outbound_messages;"))[0][0]) : 0;
}

/** Application roles with a session: { role, application }. */
export async function sessions(db) {
  const rows = await db.sql("SELECT DISTINCT usename, application_name FROM pg_catalog.pg_stat_activity WHERE usename LIKE 'docrelay\\_%' AND usename <> 'docrelay_admin';");
  return rows.map(([role, application = ""]) => ({ role, application }));
}

/** Migration ids of a checkout, from the file names below src. */
export function checkoutMigrations(root) {
  const ids = new Set();
  for (const path of readdirSync(join(root, "src"), { recursive: true })) {
    const id = /\/Migrations\/(\d{14}_\w+)\.cs$/.exec(path)?.[1];
    if (id) ids.add(id);
  }
  return ids;
}

/** Applied migrations this checkout does not know: a newer branch used this database. */
export async function unknownMigrations(db, root) {
  const tables = await db.sql("SELECT quote_ident(schemaname) FROM pg_catalog.pg_tables WHERE tablename = '__EFMigrationsHistory';");
  if (tables.length === 0) return [];
  const applied = await db.sql(`${tables.map(([schema]) => `SELECT "MigrationId" FROM ${schema}."__EFMigrationsHistory"`).join(" UNION ")};`);
  const known = checkoutMigrations(root);
  return applied.map(([id]) => id).filter((id) => !known.has(id)).sort();
}
