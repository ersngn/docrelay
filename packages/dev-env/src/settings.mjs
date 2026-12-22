// Owner-approved DEVX-01 settings. All services listen on loopback only.
import { join } from "node:path";

const V4 = ["127.0.0.1"];
const LOCALHOST = ["127.0.0.1", "::1"]; // browsers may resolve "localhost" to either address

/**
 * One environment. `pnpm dev` always uses DEFAULT; only the tests and the acceptance suite describe others, and no option
 * or variable of the commands selects one.
 */
export function describeInstance({ name, project, ports }) {
  return Object.freeze({
    name, project, ports: Object.freeze(ports),
    volume: `${project}_postgres-data`,
    network: `${project}_default`,
    containers: [`${project}-postgres-1`, `${project}-mailpit-1`],
    portal: `https://localhost:${ports.portal}`,
    marketing: `http://localhost:${ports.marketing}`,
    api: `http://127.0.0.1:${ports.api}`,
    mailpit: `http://127.0.0.1:${ports.mailpit}`,
  });
}

export const DEFAULT = describeInstance({
  name: "default",
  project: "docrelay-dev",
  ports: { portal: 3443, portalInternal: 3444, marketing: 3401, api: 5480, postgres: 55470, smtp: 11470, mailpit: 18470 },
});

export const reservedPorts = ({ ports }) => [
  { port: ports.portal, service: "Portal HTTPS", hosts: LOCALHOST },
  { port: ports.portalInternal, service: "Portal, internal", hosts: V4 },
  { port: ports.marketing, service: "Marketing", hosts: LOCALHOST },
  { port: ports.api, service: "API", hosts: V4 },
  { port: ports.postgres, service: "PostgreSQL", hosts: V4 },
  { port: ports.smtp, service: "Mailpit SMTP", hosts: V4 },
  { port: ports.mailpit, service: "Mailpit UI", hosts: V4 },
];

/** The label that ties the volume and the containers to the saved state. */
export const INSTANCE_LABEL = "com.docrelay.dev.instance";
/** The edge forwards at most this long after the start of a successful proof (milliseconds). */
export const LEASE = 15_000;
export const GUARD_HEADER = "x-docrelay-dev-edge";
export const GUARD_TEXT = "This port is internal to the DocRelay development environment.\n";
export const GUIDE = "LOCAL_ENVIRONMENT.md";

/** Everything the environment keeps on this computer. `state` is precious; `run` and `build` are disposable. */
export function locations(home, { name }) {
  const root = join(home, ".docrelay"), dev = join(root, "dev");
  return { root, dev, state: join(dev, name), run: join(dev, `${name}.run`), build: join(dev, `${name}.build`) };
}

/** Whether a container belongs to the saved state. */
export const belongs = (container, manifest) => Boolean(container && manifest && container.instanceId === manifest.instanceId);

export const APPLICATIONS = ["edge", "portal", "marketing", "api", "worker"];
