// The commands that only read. The Doctor and `dev:status` can start nothing else.
import { accepts, execute } from "./execute.mjs";
import { INSTANCE_LABEL } from "./settings.mjs";

export { childEnvironment } from "./execute.mjs";

const PROJECT_LABEL = '{{.Label "com.docker.compose.project"}}', OWN_LABEL = `{{.Label "${INSTANCE_LABEL}"}}`;
export const FORMATS = {
  endpoint: "{{json .Endpoints.docker.Host}}",
  server: "{{.Server.Version}}",
  engine: "{{json .ID}}",
  containers: `{{.Names}}\t${PROJECT_LABEL}\t${OWN_LABEL}\t{{.Ports}}\t{{.Status}}`,
  volumes: `{{.Name}}\t${OWN_LABEL}`,
  networks: `{{.Name}}\t${PROJECT_LABEL}`,
};
export const SECURITY = "/usr/bin/security";
export const PROCESS_COLUMNS = "pid=,pgid=,uid=,state=,lstart=";

const ALLOWED = [
  ["dotnet", "--list-sdks"],
  ["dotnet", "--version"],
  // The tool itself, not `dotnet dev-certs`: the SDK's first run may create a certificate.
  ["dotnet", /^\/.+\/DotnetTools\/dotnet-dev-certs\/[^/]+\/tools\/[^/]+\/any\/dotnet-dev-certs\.dll$/, "https", "--check-trust-machine-readable"],
  ["docker", "context", "inspect", "--format", FORMATS.endpoint],
  ["docker", "version", "--format", FORMATS.server],
  ["docker", "info", "--format", FORMATS.engine],
  ["docker", "compose", "version", "--short"],
  ["docker", "ps", "--all", "--no-trunc", "--format", FORMATS.containers],
  ["docker", "volume", "ls", "--format", FORMATS.volumes],
  ["docker", "network", "ls", "--format", FORMATS.networks],
  ["pnpm", "--version"],
  ["lsof", "-nP", /^-iTCP:\d{1,5}$/, "-sTCP:LISTEN", "-Fpc"],
  ["ps", "-axo", PROCESS_COLUMNS],
  // Public certificates and identity names only; neither query reads a private key.
  [SECURITY, "find-certificate", "-a", "-c", "localhost", "-p"],
  [SECURITY, "find-identity", "-p", "ssl-server", "-s", "localhost"],
];

export const isAllowed = (file, args) => accepts(ALLOWED, file, args);

export async function run(file, args, options) {
  if (!isAllowed(file, args)) throw new Error("This command is not on the read-only allowlist.");
  return execute(file, args, options);
}
