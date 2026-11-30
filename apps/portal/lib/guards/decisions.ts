import type {
  BusinessIdentityPort,
  Denied,
  OpsSessionPort,
  PortResult,
  RecipientAccessPort,
  MembershipRole,
  RecipientGrant,
  WorkspaceMembership,
} from "./types.ts";

/*
 * Server-side guard decisions (F05-T02). Pure functions over injected ports, default deny:
 * anything that cannot be verified, including a throwing port, is `unavailable`. The route
 * `workspaceId` is only a selector (SAD §07): it must be a UUID (OpenAPI WorkspaceId) and the
 * membership answer must be for exactly that workspace. Cross-tenant and non-member requests are
 * indistinguishable (`not-found`). Port values are validated, never trusted by status alone, and only
 * the fields a shell needs are passed on (a port that returns a whole API object leaks nothing).
 */

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const ROLES: readonly MembershipRole[] = ["owner", "admin", "member", "viewer"];
const BASE_OPS_PERMISSION = "ops.session";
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
  // A malformed `ok` session never reaches membership authorization.
  const s = session.value as { userId?: unknown } | null | undefined;
  if (!s || typeof s !== "object" || typeof s.userId !== "string" || s.userId.trim() === "") return deny("unavailable");

  const membership = await settle(() => port.workspaceMembership(workspaceId));
  if (membership.status === "unavailable") return deny("unavailable");
  if (membership.status === "none") return deny("not-found");
  const m = membership.value as Partial<WorkspaceMembership> | null;
  if (!m || typeof m.workspaceId !== "string" || typeof m.name !== "string" || !ROLES.includes(m.role as MembershipRole)) return deny("unavailable");
  if (m.workspaceId.toLowerCase() !== workspaceId.toLowerCase()) return deny("not-found");
  return { kind: "allowed", workspace: { workspaceId: m.workspaceId, name: m.name, role: m.role as MembershipRole } };
}

export async function decideRecipientAccess(port: RecipientAccessPort): Promise<{ kind: "allowed"; grant: RecipientGrant } | Denied> {
  const grant = await settle(() => port.currentGrant());
  if (grant.status === "unavailable") return deny("unavailable");
  if (grant.status === "none") return deny("expired");
  const g = grant.value as Partial<RecipientGrant> | null;
  if (!g || typeof g.organizationName !== "string") return deny("unavailable");
  return { kind: "allowed", grant: { organizationName: g.organizationName } };
}

/** Every ops route needs a platform session with MFA (exactly `true`) and `ops.session`; a page permission is required in addition. */
export async function decideOpsAccess(port: OpsSessionPort, required?: string): Promise<{ kind: "allowed" } | Denied> {
  const operator = await settle(() => port.currentOperator());
  if (operator.status === "unavailable") return deny("unavailable");
  if (operator.status === "none") return deny("unauthenticated");
  const o = operator.value as Partial<{ mfa: unknown; permissions: unknown }> | null;
  if (!o || !Array.isArray(o.permissions)) return deny("unavailable");
  const needed = required ? [BASE_OPS_PERMISSION, required] : [BASE_OPS_PERMISSION];
  if (o.mfa !== true || !needed.every((p) => (o.permissions as unknown[]).includes(p))) return deny("forbidden");
  return { kind: "allowed" };
}
