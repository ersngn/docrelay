/*
 * F05-T02 guard seam. Three separate authorization contexts (SAD §07, OpenAPI security schemes
 * businessCookie / recipientCookie / platformCookie): a business session never grants recipient or
 * ops access, and each guard only ever receives its own port.
 *
 * Ports are the integration seam for the Identity (I01/I02), Workspaces (W01), Access (A01/A02) and
 * Platform modules. A port answers from the server-side session; nothing here trusts a URL segment,
 * a role in client state or a claim in the request.
 */

export type MembershipRole = "owner" | "admin" | "member" | "viewer";

/** ok = verified answer · none = verified absence (no session / not a member / no grant) · unavailable = cannot verify. */
export type PortResult<T> = { status: "ok"; value: T } | { status: "none" } | { status: "unavailable" };

/** Mirrors `getWorkspace` (GET /workspaces/{workspaceId} → WorkspaceView: id, name, role). */
export interface WorkspaceMembership {
  workspaceId: string;
  name: string;
  role: MembershipRole;
}

export interface BusinessIdentityPort {
  /** The caller's verified business session (businessCookie); `none` for missing or expired. */
  currentSession(): Promise<PortResult<{ userId: string }>>;
  /**
   * Live membership of the session user in this workspace; `none` for non-member or unknown
   * (indistinguishable). Takes no user id: the adapter resolves the user from the same verified
   * server-side session (cookie), never from a value supplied by the browser.
   */
  workspaceMembership(workspaceId: string): Promise<PortResult<WorkspaceMembership>>;
}

/** Minimal data a recipient shell may show, only after the scoped grant (recipientCookie) is verified. */
export interface RecipientGrant {
  organizationName: string;
}

export interface RecipientAccessPort {
  /** The scoped recipient grant; `none` for missing, expired or revoked. */
  currentGrant(): Promise<PortResult<RecipientGrant>>;
}

export interface OpsOperator {
  /** Platform permissions from the permission matrix (`ops.*`). */
  permissions: readonly string[];
  /** MFA completed for this platform session (required for every ops permission). */
  mfa: boolean;
}

export interface OpsSessionPort {
  /** The platform operator session (platformCookie); `none` when absent or expired. */
  currentOperator(): Promise<PortResult<OpsOperator>>;
}

export type DenialReason = "unauthenticated" | "expired" | "not-found" | "forbidden" | "unavailable";
export type Denied = { kind: "denied"; reason: DenialReason };
