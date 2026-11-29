import { assertPreflight } from "./lib/deploy-preflight.mjs";

// Fails dev/build/start on a hosted environment without a real https MARKETING_SITE_URL, and always
// refuses MARKETING_PUBLIC_LAUNCH. Local development and CI are unaffected.
assertPreflight(process.env);

/**
 * Public marketing site (separate deployable app). Preview must stay non-indexed until owner
 * approval (marketing rules). All pages are static, so the CSP cannot use per-request nonces;
 * inline scripts/styles emitted by Next.js are allowed, every third-party origin is not.
 * `form-action 'none'` guarantees the mock early-access form cannot post anywhere, even without JS.
 * PRODUCTION BLOCKER: 'unsafe-inline' is acceptable only for the access-protected preview. A public
 * launch needs a reviewed nonce/hash strategy (docs/marketing/PREVIEW_DEPLOYMENT.md).
 * @type {import('next').NextConfig}
 */
const isDev = process.env.NODE_ENV === "development";

const csp = [
  "default-src 'self'",
  `script-src 'self' 'unsafe-inline'${isDev ? " 'unsafe-eval'" : ""}`,
  "style-src 'self' 'unsafe-inline'",
  "img-src 'self' data:",
  "font-src 'self'",
  `connect-src 'self'${isDev ? " ws:" : ""}`,
  "object-src 'none'",
  "base-uri 'self'",
  "form-action 'none'",
  "frame-ancestors 'none'",
].join("; ");

const nextConfig = {
  poweredByHeader: false,
  reactStrictMode: true,
  // Two root layouts (language chooser + [locale]) need a global 404 for unmatched URLs.
  experimental: { globalNotFound: true },
  async headers() {
    return [
      {
        source: "/:path*",
        headers: [
          { key: "X-Robots-Tag", value: "noindex, nofollow" },
          { key: "X-Frame-Options", value: "DENY" },
          { key: "X-Content-Type-Options", value: "nosniff" },
          { key: "Referrer-Policy", value: "strict-origin-when-cross-origin" },
          { key: "Content-Security-Policy", value: csp },
          { key: "Permissions-Policy", value: "camera=(), microphone=(), geolocation=(), payment=()" },
        ],
      },
    ];
  },
};

export default nextConfig;
