import type { BusinessIdentityPort, OpsSessionPort, RecipientAccessPort } from "./types.ts";

/*
 * Production ports. The Identity, Workspaces membership, recipient Access and Platform endpoints are
 * specified in docs/api/openapi.yaml but not implemented yet (I01/I02, W01, A01/A02 depend on F05),
 * so every production port is UNCONFIGURED and answers `unavailable`: all guarded routes fail closed.
 *
 * There is deliberately no environment switch, development identity or fixture adapter here. Tests
 * inject their own ports into the decision functions (test/guards.test.ts).
 *
 * Integration seam for later stories (BFF, server-side only, same-origin cookie forwarded):
 *  - business.currentSession      → GET /api/v1/me (businessCookie): 200 = ok, 401 = none
 *  - business.workspaceMembership → GET /api/v1/workspaces/{id} (WorkspaceView.role): 200 = ok, 404 = none
 *  - recipient.currentGrant       → GET /api/v1/recipient/collection (recipientCookie): 200 = ok, 401/404 = none
 *  - ops.currentOperator          → platform session (platformCookie) with ops.* permissions and MFA
 *  Any other status, timeout or transport error must map to `unavailable`.
 */
const unconfigured = async () => ({ status: "unavailable" as const });

export function productionPorts(): { business: BusinessIdentityPort; recipient: RecipientAccessPort; ops: OpsSessionPort } {
  return {
    business: { currentSession: unconfigured, workspaceMembership: unconfigured },
    recipient: { currentGrant: unconfigured },
    ops: { currentOperator: unconfigured },
  };
}
