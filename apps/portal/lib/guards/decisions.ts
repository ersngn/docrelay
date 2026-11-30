import type {
  BusinessIdentityPort,
  Denied,
  OpsSessionPort,
  PortResult,
  RecipientAccessPort,
  RecipientGrant,
  WorkspaceMembership,
} from "./types.ts";

/*
 * Server-side guard decisions (F05-T02). Pure functions over injected ports, default deny:
 * anything that cannot be verified, including a throwing port, is `unavailable`. The route
 * `workspaceId` is only a selector (SAD §07): it must be a UUID (OpenAPI WorkspaceId) and the
 * membership answer must be for exactly that workspace. Cross-tenant and non-member requests are
 * indistinguishable (`not-found`).
 */

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const deny = (reason: Denied["reason"]): Denied => ({ kind: "denied", reason });

async function settle<T>(call: () => Promise<PortResult<T>>): Promise<PortResult<T>> {
  try {
    const result = await call();
    return result && (result.status === "ok" || result.status === "none") ? result : { status: "unavailable" };
  } catch {
    return { status: "unavailable" };
  }
}

export async function decideWorkspaceAccess(
  port: BusinessIdentityPort,
  workspaceId: string,
): Promise<{ kind: "allowed"; workspace: WorkspaceMembership } | Denied> {
  if (!UUID.test(workspaceId)) return deny("not-found");

  const session = await settle(() => port.currentSession());
  if (session.status === "unavailable") return deny("unavailable");
  if (session.status === "none") return deny("unauthenticated");

  const membership = await settle(() => port.workspaceMembership(workspaceId));
  if (membership.status === "unavailable") return deny("unavailable");
  if (membership.status === "none") return deny("not-found");
  if (membership.value.workspaceId.toLowerCase() !== workspaceId.toLowerCase()) return deny("not-found");
  return { kind: "allowed", workspace: membership.value };
}

export async function decideRecipientAccess(port: RecipientAccessPort): Promise<{ kind: "allowed"; grant: RecipientGrant } | Denied> {
  const grant = await settle(() => port.currentGrant());
  if (grant.status === "unavailable") return deny("unavailable");
  if (grant.status === "none") return deny("expired");
  return { kind: "allowed", grant: grant.value };
}

/** Every ops route needs a platform session with MFA and `ops.session`; pages may require more. */
export async function decideOpsAccess(port: OpsSessionPort, required: string = "ops.session"): Promise<{ kind: "allowed" } | Denied> {
  const operator = await settle(() => port.currentOperator());
  if (operator.status === "unavailable") return deny("unavailable");
  if (operator.status === "none") return deny("unauthenticated");
  if (!operator.value.mfa || !operator.value.permissions.includes(required)) return deny("forbidden");
  return { kind: "allowed" };
}
