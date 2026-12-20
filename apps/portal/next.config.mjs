/**
 * Authenticated business/recipient/ops portal. Security headers are a scaffold baseline. CSRF is the API's
 * (I01-T02, through the same-origin gateway); a Content-Security-Policy is not set yet (G01-T02), including on
 * the registration pages. F05-T02: guarded areas are never cached.
 * @type {import('next').NextConfig}
 */
const nextConfig = {
  poweredByHeader: false,
  // `*.e2e.tsx` pages (throwing error-boundary fixtures) exist only in builds made for the browser
  // tests with DOCRELAY_PORTAL_E2E_FIXTURES=1; normal and production builds never contain them.
  pageExtensions: process.env.DOCRELAY_PORTAL_E2E_FIXTURES === "1" ? ["e2e.tsx", "tsx", "ts"] : ["tsx", "ts"],
  // Unmatched URLs (unsupported locales, unprefixed paths) get the bilingual app/global-not-found.tsx.
  experimental: { globalNotFound: true },
  reactStrictMode: true,
  // The shared component library ships TypeScript source.
  transpilePackages: ["@docrelay/ui"],
  async headers() {
    return [
      {
        source: "/:path*",
        headers: [
          { key: "X-Robots-Tag", value: "noindex, nofollow" },
          { key: "X-Frame-Options", value: "DENY" },
          { key: "X-Content-Type-Options", value: "nosniff" },
          { key: "Referrer-Policy", value: "no-referrer" },
        ],
      },
      // Workspace, recipient and ops areas: no shared or browser caching of authorization-dependent pages.
      ...["w", "r", "ops"].map((area) => ({
        source: `/:locale(tr|en)/${area}/:path*`,
        headers: [{ key: "Cache-Control", value: "no-store" }],
      })),
      { source: "/:locale(tr|en)/ops", headers: [{ key: "Cache-Control", value: "no-store" }] },
      // Registration and account completion (I01-T02): never cached, and no address or token kept by a cache.
      // Sign-in (I02): never cached. Workspace selection and onboarding (W01): per-user, never cached.
      // Account security (I04): per-user, after a step-up shows the authenticator secret and recovery codes; never cached.
      ...["signup", "verify-email", "login", "workspaces", "onboarding", "account"].map((page) => ({
        source: `/:locale(tr|en)/${page}`,
        headers: [{ key: "Cache-Control", value: "no-store" }],
      })),
      { source: "/api/:path*", headers: [{ key: "Cache-Control", value: "no-store" }] },
    ];
  },
};

export default nextConfig;
