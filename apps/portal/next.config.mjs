/**
 * Authenticated business/recipient/ops portal. Security headers are a scaffold baseline (CSP and CSRF
 * arrive with the Identity/API integration). F05-T02: guarded areas are never cached.
 * @type {import('next').NextConfig}
 */
const nextConfig = {
  poweredByHeader: false,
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
    ];
  },
};

export default nextConfig;
