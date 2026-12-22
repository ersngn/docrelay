// The commands that change something, each bound to one instance's project, volume and container. Only the start and stop
// modules may import this one (enforced by a test). There is no command that removes a volume, container or network.
import { accepts, execute } from "./execute.mjs";
import { INSTANCE_LABEL } from "./settings.mjs";

const UUID = "[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}";
export const PSQL = ["psql", "-X", "-q", "-At", "-v", "ON_ERROR_STOP=1", "-U", "docrelay_admin", "-d", "docrelay", "-f", "-"];

const allowed = ({ project, volume, containers }) => [
  ["docker", "volume", "create", "--label", new RegExp(`^${INSTANCE_LABEL.replaceAll(".", "\\.")}=${UUID}$`), volume],
  ["docker", "compose", "-p", project, "-f", /^\/.+\/infra\/docker\/compose\.yaml$/, "-f", /^\/.+\/packages\/dev-env\/compose\.dev\.yaml$/,
    "--env-file", /^\/.+\/compose\.env$/, "up", "-d", "--wait", "--wait-timeout", /^\d{1,4}$/, "postgres", "mailpit"],
  // Without Compose files: with them, Compose needs the password file even to stop.
  ["docker", "compose", "-p", project, "stop", "--timeout", /^\d{1,3}$/],
  ["docker", "exec", "-i", containers[0], ...PSQL],
];

export const isChangeAllowed = (instance, file, args) => accepts(allowed(instance), file, args);

export const createChange = (instance) => async (file, args, options) => {
  if (!isChangeAllowed(instance, file, args)) throw new Error("This command is not on the allowlist for changes.");
  return execute(file, args, options);
};
