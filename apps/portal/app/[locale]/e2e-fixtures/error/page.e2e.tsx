/*
 * E2E-ONLY fixture (F05-T03). Compiled only when the build sets DOCRELAY_PORTAL_E2E_FIXTURES=1 (see
 * next.config.mjs `pageExtensions`); normal and production builds do not contain this route, which
 * test/routes.test.mjs and test/app.test.mjs assert. It throws a synthetic error whose message looks
 * sensitive, so the browser tests can prove the boundary never renders the thrown value. No data,
 * no guards bypassed, no identity.
 */
export const dynamic = "force-dynamic";

export default function ThrowingFixture(): never {
  throw new Error("synthetic-failure token=kX9-synthetic-opaque-token-7Qm2 workspace=0f8fad5b-d9cb-469f-a165-70867728950e");
}
