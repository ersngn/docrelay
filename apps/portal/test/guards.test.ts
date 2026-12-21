// F05-T02 route-guard decision matrix. Pure decisions over injected ports; no network, no real identities.
import assert from "node:assert/strict";
import { test } from "node:test";

import { businessNavigation } from "../lib/guards/navigation.ts";
import { decideOpsAccess, decideRecipientAccess, decideWorkspaceAccess } from "../lib/guards/decisions.ts";
import { productionPorts } from "../lib/guards/ports.ts";
import type { BusinessSession } from "../lib/auth/sessionCheck.ts";
import type { BusinessIdentityPort, OpsSessionPort, PortResult, RecipientAccessPort, WorkspaceMembership } from "../lib/guards/types.ts";

const WS_A = "0f8fad5b-d9cb-469f-a165-70867728950e";
const WS_B = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
const ok = <T>(value: T): PortResult<T> => ({ status: "ok", value });
const none: PortResult<never> = { status: "none" };
const unavailable: PortResult<never> = { status: "unavailable" };

/** Test-only business port: one signed-in user who is a member of exactly `memberships`. */
function businessPort(session: PortResult<{ userId: string }>, memberships: WorkspaceMembership[] = []) {
  const calls: string[] = [];
  const port: BusinessIdentityPort = {
    currentSession: async () => session,
    workspaceMembership: async (workspaceId) => {
      calls.push(workspaceId);
      const m = memberships.find((x) => x.workspaceId === workspaceId);
      return m ? ok(m) : none;
    },
  };
  return { port, calls };
}

const memberOfA: WorkspaceMembership = { workspaceId: WS_A, name: "Örnek Danışmanlık", role: "member" };

test("member of the requested workspace is allowed and gets only that workspace", async () => {
  const { port } = businessPort(ok({ userId: "u1" }), [memberOfA]);
  assert.deepEqual(await decideWorkspaceAccess(port, WS_A), { kind: "allowed", workspace: memberOfA });
});

test("cross-workspace URL manipulation: a member of A requesting B gets an indistinguishable not-found", async () => {
  const { port } = businessPort(ok({ userId: "u1" }), [memberOfA]);
  assert.deepEqual(await decideWorkspaceAccess(port, WS_B), { kind: "denied", reason: "not-found" });
});

test("a membership answer for a different workspace than requested is rejected (no leakage)", async () => {
  const port: BusinessIdentityPort = {
    currentSession: async () => ok({ userId: "u1" }),
    workspaceMembership: async () => ok(memberOfA),
  };
  assert.deepEqual(await decideWorkspaceAccess(port, WS_B), { kind: "denied", reason: "not-found" });
});

test("authenticated user without any membership is denied", async () => {
  const { port } = businessPort(ok({ userId: "u1" }), []);
  assert.deepEqual(await decideWorkspaceAccess(port, WS_A), { kind: "denied", reason: "not-found" });
});

test("unauthenticated or expired session is denied before any membership lookup", async () => {
  const { port, calls } = businessPort(none, [memberOfA]);
  assert.deepEqual(await decideWorkspaceAccess(port, WS_A), { kind: "denied", reason: "unauthenticated" });
  assert.deepEqual(calls, []);
});

test("malformed workspace id is not-found without consulting any port", async () => {
  const { port, calls } = businessPort(ok({ userId: "u1" }), [memberOfA]);
  for (const bad of ["", "ws_1", "../" + WS_A, WS_A + "x", "%2e%2e"]) {
    assert.deepEqual(await decideWorkspaceAccess(port, bad), { kind: "denied", reason: "not-found" }, bad);
  }
  assert.deepEqual(calls, []);
});

test("fail closed: unavailable session, unavailable membership or a throwing port all deny", async () => {
  assert.deepEqual(await decideWorkspaceAccess(businessPort(unavailable).port, WS_A), { kind: "denied", reason: "unavailable" });
  const membershipDown: BusinessIdentityPort = { currentSession: async () => ok({ userId: "u1" }), workspaceMembership: async () => unavailable };
  assert.deepEqual(await decideWorkspaceAccess(membershipDown, WS_A), { kind: "denied", reason: "unavailable" });
  const throwing: BusinessIdentityPort = {
    currentSession: async () => {
      throw new Error("network");
    },
    workspaceMembership: async () => ok(memberOfA),
  };
  assert.deepEqual(await decideWorkspaceAccess(throwing, WS_A), { kind: "denied", reason: "unavailable" });
});

test("recipient: a scoped grant is allowed; missing or expired grant and outages are denied", async () => {
  const grant = { organizationName: "Örnek Danışmanlık" };
  const port = (r: PortResult<typeof grant>): RecipientAccessPort => ({ currentGrant: async () => r });
  assert.deepEqual(await decideRecipientAccess(port(ok(grant))), { kind: "allowed", grant });
  assert.deepEqual(await decideRecipientAccess(port(none)), { kind: "denied", reason: "expired" });
  assert.deepEqual(await decideRecipientAccess(port(unavailable)), { kind: "denied", reason: "unavailable" });
});

test("ops: requires a platform session with MFA and the ops permission; business context never counts", async () => {
  const port = (r: PortResult<{ permissions: string[]; mfa: boolean }>): OpsSessionPort => ({ currentOperator: async () => r });
  assert.deepEqual(await decideOpsAccess(port(ok({ permissions: ["ops.session"], mfa: true }))), { kind: "allowed" });
  assert.deepEqual(await decideOpsAccess(port(ok({ permissions: ["ops.session"], mfa: false }))), { kind: "denied", reason: "forbidden" });
  assert.deepEqual(await decideOpsAccess(port(ok({ permissions: ["ops.health.read"], mfa: true }))), { kind: "denied", reason: "forbidden" });
  assert.deepEqual(await decideOpsAccess(port(none)), { kind: "denied", reason: "unauthenticated" });
  assert.deepEqual(await decideOpsAccess(port(unavailable)), { kind: "denied", reason: "unavailable" });
});

test("contexts are separate: a workspace owner has no recipient or ops access through business identity", async () => {
  const productionLike = productionPorts(async () => ({ status: "signedIn", userId: "01937a4f-0c3e-7d55-8a9a-2f1d6c0b9e11", expiresAt: "2026-12-08T20:00:00Z" }));
  const owner = businessPort(ok({ userId: "u1" }), [{ ...memberOfA, role: "owner" }]);
  assert.equal((await decideWorkspaceAccess(owner.port, WS_A)).kind, "allowed");
  // Recipient and ops decisions only accept their own ports; with no recipient grant / platform session they deny.
  assert.equal((await decideRecipientAccess(productionLike.recipient)).kind, "denied");
  assert.equal((await decideOpsAccess(productionLike.ops)).kind, "denied");
});

test("production ports: the business session comes from the API (I02); membership, recipient and ops stay unconfigured", async () => {
  const before = process.env.DOCRELAY_AUTH_FIXTURES;
  process.env.DOCRELAY_AUTH_FIXTURES = "1"; // no environment switch may turn on a permissive adapter
  const signedIn: BusinessSession = { status: "signedIn", userId: "01937a4f-0c3e-7d55-8a9a-2f1d6c0b9e11", expiresAt: "2026-12-08T20:00:00Z" };
  try {
    // A verified session is authentication only: without W01 membership every workspace is still unavailable.
    const p = productionPorts(async () => signedIn);
    assert.deepEqual(await decideWorkspaceAccess(p.business, WS_A), { kind: "denied", reason: "unavailable" });
    assert.deepEqual(await decideWorkspaceAccess(productionPorts(async () => ({ status: "signedOut", cookiePresented: true })).business, WS_A), { kind: "denied", reason: "unauthenticated" });
    assert.deepEqual(await decideWorkspaceAccess(productionPorts(async () => ({ status: "unavailable" })).business, WS_A), { kind: "denied", reason: "unavailable" });
    assert.deepEqual(await decideWorkspaceAccess(productionPorts(async () => { throw new Error("x"); }).business, WS_A), { kind: "denied", reason: "unavailable" });
    assert.deepEqual(await decideRecipientAccess(p.recipient), { kind: "denied", reason: "unavailable" });
    assert.deepEqual(await decideOpsAccess(p.ops), { kind: "denied", reason: "unavailable" });
  } finally {
    if (before === undefined) delete process.env.DOCRELAY_AUTH_FIXTURES;
    else process.env.DOCRELAY_AUTH_FIXTURES = before;
  }
});

test("navigation shows only implemented destinations, filtered by role (presentation only, not authorization; W01 D-13)", () => {
  const keys = (role: WorkspaceMembership["role"]) => businessNavigation(role).map((i) => i.key);
  // C01-T02: Contacts exists; every role sees it (Viewer reads only, UX-D07 Contacts). T02-T02: Templates exists; every
  // role sees the library (BUS-11 O/A/M/V; the builder is O/A/M). Hiding is presentation only.
  // W02-T02: workspace settings exist for Owner and Admin only (BUS-17 "Rol: O/A", OD-W02-4). B01-T03 (UI-4): billing and
  // usage exist for Owner and Admin only (BUS-18 "Rol: Owner; Admin kullanım görüntüleme"). U01-T02 (UI-1..3): activity
  // exists for Owner and Admin only until K01 (OD-U01-2); Member and Viewer never see the entry.
  for (const role of ["owner", "admin"] as const) assert.deepEqual(keys(role), ["home", "contacts", "templates", "activity", "billing", "settings"]);
  for (const role of ["member", "viewer"] as const) assert.deepEqual(keys(role), ["home", "contacts", "templates"]);
  for (const item of businessNavigation("owner")) assert.match(item.path, /^(?:\/[a-z/-]+)?$/, "relative, static path segment");
});

// Security review hardening: port values are validated, never trusted by status alone.
test("malformed ops values deny: string mfa, non-array permissions, missing fields", async () => {
  const port = (value: unknown): OpsSessionPort => ({ currentOperator: async () => ({ status: "ok", value }) as PortResult<never> });
  for (const value of [{ mfa: "false", permissions: ["ops.session"] }, { mfa: 1, permissions: ["ops.session"] }, { mfa: true, permissions: "ops.session" }, { mfa: true }, null]) {
    assert.equal((await decideOpsAccess(port(value))).kind, "denied", JSON.stringify(value));
  }
});

test("a per-page ops permission still requires the base ops.session permission", async () => {
  const port = (permissions: string[]): OpsSessionPort => ({ currentOperator: async () => ok({ permissions, mfa: true }) });
  assert.deepEqual(await decideOpsAccess(port(["ops.jobs.read"]), "ops.jobs.read"), { kind: "denied", reason: "forbidden" });
  assert.deepEqual(await decideOpsAccess(port(["ops.session", "ops.jobs.read"]), "ops.jobs.read"), { kind: "allowed" });
});

test("malformed membership values deny and allowed results carry only id, name and role", async () => {
  const port = (value: unknown): BusinessIdentityPort => ({
    currentSession: async () => ok({ userId: "u1" }),
    workspaceMembership: async () => ({ status: "ok", value }) as PortResult<never>,
  });
  for (const value of [{ workspaceId: WS_A, name: "X", role: "superuser" }, { workspaceId: WS_A, role: "owner" }, { name: "X", role: "owner" }, "owner", null]) {
    assert.equal((await decideWorkspaceAccess(port(value), WS_A)).kind, "denied", JSON.stringify(value));
  }
  const extra = { workspaceId: WS_A, name: "Örnek", role: "admin", billingCountry: "TR", internalNote: "secret" };
  assert.deepEqual(await decideWorkspaceAccess(port(extra), WS_A), { kind: "allowed", workspace: { workspaceId: WS_A, name: "Örnek", role: "admin" } });
});

test("malformed recipient grants deny and allowed grants carry only the organisation name", async () => {
  const port = (value: unknown): RecipientAccessPort => ({ currentGrant: async () => ({ status: "ok", value }) as PortResult<never> });
  for (const value of [{}, { organizationName: 42 }, null]) assert.equal((await decideRecipientAccess(port(value))).kind, "denied");
  assert.deepEqual(await decideRecipientAccess(port({ organizationName: "Örnek", collectionTitle: "Hassas başlık" })), { kind: "allowed", grant: { organizationName: "Örnek" } });
});

// PR #14 review: a malformed `ok` session must never reach membership authorization.
test("malformed business sessions are unavailable and never trigger a membership lookup", async () => {
  const malformed: unknown[] = [null, undefined, {}, { userId: "" }, { userId: "   " }, { userId: 42 }, { userId: null }, { userId: ["u1"] }, "u1", 7];
  for (const value of malformed) {
    const calls: string[] = [];
    const port: BusinessIdentityPort = {
      currentSession: async () => ({ status: "ok", value }) as PortResult<never>,
      workspaceMembership: async (id) => {
        calls.push(id);
        return ok(memberOfA);
      },
    };
    assert.deepEqual(await decideWorkspaceAccess(port, WS_A), { kind: "denied", reason: "unavailable" }, JSON.stringify(value) ?? "undefined");
    assert.deepEqual(calls, [], `membership port not called for ${JSON.stringify(value) ?? "undefined"}`);
  }
});

test("the membership lookup takes no caller-supplied user id; it relies on the server-side session only", async () => {
  // Port contract (checked by `tsc` in the portal typecheck): workspaceMembership(workspaceId) has no
  // user parameter. The BFF adapter resolves the user from the same verified session cookie, never
  // from a browser-supplied userId.
  const port: BusinessIdentityPort = { currentSession: async () => ok({ userId: "u1" }), workspaceMembership: async () => none };
  // @ts-expect-error a user id is not part of the membership port
  assert.deepEqual(await port.workspaceMembership(WS_A, "attacker-supplied-user"), none);
});
