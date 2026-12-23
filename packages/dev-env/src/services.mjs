// What each application process gets: program, folder, environment, configuration (design section 3.4).
import { join } from "node:path";
import { pathToFileURL } from "node:url";
import { hostFolder, hostProgram } from "./build.mjs";
import { childEnvironment } from "./execute.mjs";

const TERMS = "synthetic-terms-1", MARKETING = "synthetic-marketing-1"; // visibly synthetic, equal in API and Portal
const QUIET = { DOTNET_CLI_TELEMETRY_OPTOUT: "1", DOTNET_NOLOGO: "1", DOTNET_GENERATE_ASPNET_CERTIFICATE: "false" };
const HOST_LOGGING = { "Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command": "Warning" };

const connection = (instance, runId, role) => `Host=127.0.0.1;Port=${instance.ports.postgres};Database=docrelay;Username=docrelay_${role};Application Name=${runId}`;

/** The isolated user-secrets files of API and Worker. */
export function hostSettings({ instance, runId, state, secrets }) {
  const outbound = { "Identity:OutboundProtection:KeyDirectory": join(state, "outbound-keys") };
  const notifications = { "Automation:NotificationProtection:KeyDirectory": join(state, "notification-keys") };
  return {
    Api: {
      "ConnectionStrings:DocRelayControl": connection(instance, runId, "control"),
      "ConnectionStrings:DocRelayRuntime": connection(instance, runId, "app"),
      "Api:Csrf:AllowedOrigins:0": instance.portal,
      "Api:ForwardedHeaders:KnownProxies:0": "127.0.0.1",
      "Api:DataProtection:KeyDirectory": join(state, "api-keys"),
      "Api:DataProtection:GenerateKeys": "true",
      ...outbound,
      ...notifications,
      "Automation:NotificationProtection:GenerateKeys": "true",
      "Identity:VerificationTokens:ActiveKeyVersion": "1",
      "Identity:VerificationTokens:Keys:1": secrets.verificationKey,
      "Identity:Consent:TermsVersion": TERMS,
      "Identity:Consent:MarketingVersion": MARKETING,
    },
    Worker: {
      "ConnectionStrings:DocRelayRuntime": connection(instance, runId, "app"),
      "ConnectionStrings:DocRelayScheduler": connection(instance, runId, "scheduler"),
      "ConnectionStrings:DocRelayMailer": connection(instance, runId, "mailer"),
      ...outbound,
      ...notifications,
      "Automation:EmailDelivery:Enabled": "true",
      "Automation:EmailDelivery:RecipientOrigin": instance.portal,
      "Email:Smtp:Host": "127.0.0.1",
      "Email:Smtp:Port": String(instance.ports.smtp),
      "Email:Smtp:Security": "None",
      "Email:Smtp:AllowUnencryptedLoopback": "true",
      "Email:Smtp:FromAddress": "no-reply@docrelay.example.test",
      "Email:Smtp:MessageIdDomain": "docrelay.example.test",
      "Identity:EmailDelivery:PortalOrigin": instance.portal,
      "Identity:EmailDelivery:KeyRingCheckInterval": "00:00:05",
    },
  };
}

/** Program, arguments, folder and environment of every process the host starts. No secret is among them. */
export function describeServices({ instance, root, build, configuration, keyFile, leaseFile, runId, certificate, env }) {
  const base = childEnvironment(env), { ports } = instance;
  const host = (name, passwords, extra) => ({ file: "dotnet", args: [hostProgram(build, name)], cwd: hostFolder(build, name),
    env: { ...base, ...QUIET, PGPASSFILE: join(configuration, passwords), ...extra } });
  const next = (app, port, extra) => ({ file: process.execPath, args: [join(root, app, "node_modules/next/dist/bin/next"), "dev", "--hostname", "127.0.0.1", "--port", String(port)],
    cwd: join(root, app), env: { ...base, NEXT_TELEMETRY_DISABLED: "1", ...extra } });
  return {
    migrator: host("Migrator", "migrator.pgpass", { ConnectionStrings__DocRelayMigrator: connection(instance, runId, "migrator") }),
    api: host("Api", "api.pgpass", { ASPNETCORE_ENVIRONMENT: "Development", ASPNETCORE_URLS: instance.api, APPDATA: join(configuration, "api"), ...HOST_LOGGING }),
    worker: host("Worker", "worker.pgpass", { DOTNET_ENVIRONMENT: "Development", APPDATA: join(configuration, "worker"), ...HOST_LOGGING }),
    // Every DOCRELAY_* variable the Portal reads is set here, so no .env file can fill one (a test compares the lists).
    portal: next("apps/portal", ports.portalInternal, {
      DOCRELAY_API_ORIGIN: instance.api,
      DOCRELAY_TERMS_VERSION: TERMS,
      DOCRELAY_TERMS_URL: "/{locale}/e2e-fixtures/terms/{version}",
      DOCRELAY_PRIVACY_NOTICE_URL: "/{locale}/e2e-fixtures/privacy",
      DOCRELAY_MARKETING_CONSENT_VERSION: MARKETING,
      DOCRELAY_PORTAL_E2E_FIXTURES: "1",
      DOCRELAY_DEV_EDGE_KEY_FILE: keyFile,
      NODE_OPTIONS: `--import=${pathToFileURL(join(import.meta.dirname, "portal-guard.mjs"))}`,
    }),
    marketing: next("apps/marketing", ports.marketing, {}),
    edge: { file: process.execPath, args: [join(import.meta.dirname, "edge.mjs"), JSON.stringify({ port: ports.portal, upstreamPort: ports.portalInternal, ...certificate, keyFile, leaseFile })],
      cwd: "/", env: base },
  };
}

export const buildEnvironment = (env) => ({ ...childEnvironment(env), ...QUIET,
  ...Object.fromEntries(["HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy", "NUGET_PACKAGES"].filter((n) => env[n]).map((n) => [n, env[n]])) });
