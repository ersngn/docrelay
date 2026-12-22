// Owner-approved DEVX-01 settings (docs/evidence/DEVX-01-T01.md). All services listen on loopback only.
export const PROJECT = "docrelay-dev";
export const VOLUME = `${PROJECT}_postgres-data`;
export const NETWORK = `${PROJECT}_default`;

const V4 = ["127.0.0.1"];
const LOCALHOST = ["127.0.0.1", "::1"]; // browsers may resolve "localhost" to either address
export const PORTS = [
  { port: 3443, service: "Portal HTTPS", hosts: LOCALHOST },
  { port: 3401, service: "Marketing", hosts: LOCALHOST },
  { port: 5480, service: "API", hosts: V4 },
  { port: 55470, service: "PostgreSQL", hosts: V4 },
  { port: 11470, service: "Mailpit SMTP", hosts: V4 },
  { port: 18470, service: "Mailpit UI", hosts: V4 },
];

/** Saved local state, relative to the home directory. DEVX-01-T02 creates it; the Doctor only looks. */
export const STATE_DIRECTORY = ".docrelay/dev/default";
export const DOCS = "docs/development/LOCAL_ENVIRONMENT.md";
