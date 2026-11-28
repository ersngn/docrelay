// Deployment preflight for the marketing preview. Loaded by next.config.mjs, so it runs before
// `next dev`, `next build` and `next start`. Local development and CI (not hosted) pass without
// configuration; a hosted environment must declare a real https origin so canonical and hreflang
// links never point at localhost. See docs/marketing/PREVIEW_DEPLOYMENT.md.

const LOCAL_HOSTS = new Set(["localhost", "127.0.0.1", "0.0.0.0", "[::1]", "::1"]);

/** Hosting platforms set these; MARKETING_HOSTED=1 covers any other host. */
export function isHosted(env) {
  return env.MARKETING_HOSTED === "1" || env.VERCEL === "1" || env.NETLIFY === "true" || env.CF_PAGES === "1";
}

const PUBLIC_LAUNCH_BLOCKERS = [
  "owner approval for public indexing (INDEXING_APPROVED stays false)",
  "CSP script-src 'unsafe-inline' must be replaced by a reviewed nonce/hash strategy",
  "privacy notice, data controller details and lead gates (check-leads) are not approved",
  "trade name/domain clearance and final OG artwork",
];

export function preflight(env) {
  const errors = [];
  const hosted = isHosted(env);

  if (env.MARKETING_PUBLIC_LAUNCH && env.MARKETING_PUBLIC_LAUNCH !== "0") {
    errors.push(`Public launch is not authorized. Unresolved blockers: ${PUBLIC_LAUNCH_BLOCKERS.join("; ")}.`);
  }

  if (hosted) {
    const raw = env.MARKETING_SITE_URL;
    if (!raw) {
      errors.push("MARKETING_SITE_URL is required for any hosted preview (canonical/hreflang origin).");
    } else {
      let url;
      try {
        url = new URL(raw);
      } catch {
        errors.push("MARKETING_SITE_URL is not a valid URL.");
      }
      if (url) {
        const host = url.hostname.toLowerCase();
        if (url.protocol !== "https:") errors.push("MARKETING_SITE_URL must use https for a hosted preview.");
        if (LOCAL_HOSTS.has(host) || host.endsWith(".localhost") || host.endsWith(".local")) {
          errors.push(`MARKETING_SITE_URL must not be a local host (${host}) for a hosted preview.`);
        }
      }
    }
  }

  return { hosted, errors };
}

export function assertPreflight(env) {
  const { errors } = preflight(env);
  if (errors.length) throw new Error(`Marketing deployment preflight failed:\n- ${errors.join("\n- ")}`);
}
