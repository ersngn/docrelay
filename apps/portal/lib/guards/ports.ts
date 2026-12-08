import type { BusinessSession } from "../auth/sessionCheck.ts";
import type { BusinessIdentityPort, OpsSessionPort, PortResult, RecipientAccessPort } from "./types.ts";

/*
 * Production ports. The business session is verified by the Identity API since I02 (GET /api/v1/auth/session,
 * ADR-015 A8.6). Workspaces membership (W01), recipient Access (A01/A02) and Platform are not implemented yet, so
 * those ports are UNCONFIGURED and answer `unavailable`: their routes fail closed. A signed-in user therefore sees no
 * workspace content before W01 — authentication is not workspace authorization.
 *
 * There is deliberately no environment switch, development identity or fixture adapter here. Tests
 * inject their own ports into the decision functions (test/guards.test.ts).
 *
 * Integration seam for later stories (BFF, server-side only, same-origin cookie forwarded):
 *  - business.currentSession      → GET /api/v1/auth/session (businessCookie): 200 = ok, 401 = none (I02)
 *  - business.workspaceMembership → GET /api/v1/workspaces/{id} (WorkspaceView.role): 200 = ok, 404 = none
 *  - recipient.currentGrant       → GET /api/v1/recipient/collection (recipientCookie): 200 = ok, 401/404 = none
 *  - ops.currentOperator          → platform session (platformCookie) with ops.* permissions and MFA
 *  Any other status, timeout or transport error must map to `unavailable`.
 */
const unconfigured = async () => ({ status: "unavailable" as const });

async function businessSession(read: () => Promise<BusinessSession>): Promise<PortResult<{ userId: string }>> {
  const session = await read();
  if (session.status === "signedIn") return { status: "ok", value: { userId: session.userId } };
  return session.status === "signedOut" ? { status: "none" } : { status: "unavailable" };
}

/** `readSession` is the request's verified business session (lib/auth/session.ts; injected so tests need no Next.js runtime). */
export function productionPorts(readSession: () => Promise<BusinessSession>): { business: BusinessIdentityPort; recipient: RecipientAccessPort; ops: OpsSessionPort } {
  return {
    business: { currentSession: () => businessSession(readSession), workspaceMembership: unconfigured },
    recipient: { currentGrant: unconfigured },
    ops: { currentOperator: unconfigured },
  };
}
