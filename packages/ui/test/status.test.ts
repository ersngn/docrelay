// Typed status dictionary (UI_Design_System.md §06, docs/design/tokens.json `status`).
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import {
  ACCESS_STATUSES,
  COLLECTION_STATUSES,
  OVERDUE,
  REQUIREMENT_STATUSES,
  statusDefinition,
  type StatusRef,
} from "../src/status/statuses.ts";

type TokenStatus = { key: string; tr: string; tone: string; icon: string };
const tokens = JSON.parse(readFileSync(new URL("../../design-tokens/tokens.json", import.meta.url), "utf8")) as { status: TokenStatus[] };
const byKey = new Map(tokens.status.map((s) => [s.key, s]));

test("collection statuses are exactly the OpenAPI CollectionStatus values", () => {
  assert.deepEqual(Object.keys(COLLECTION_STATUSES), ["draft", "active", "completed", "cancelled", "archived"]);
});

test("requirement statuses are exactly the OpenAPI RequirementStatus values", () => {
  assert.deepEqual(Object.keys(REQUIREMENT_STATUSES), ["pending", "uploaded", "ready_for_review", "accepted", "rejected", "not_applicable", "quarantined"]);
});

test("access statuses are the §06 access dictionary only", () => {
  assert.deepEqual(Object.keys(ACCESS_STATUSES), ["link_expired", "revoked"]);
});

test("every mapping matches tokens.json key, tone, icon and approved TR label", () => {
  const all = [...Object.values(COLLECTION_STATUSES), ...Object.values(REQUIREMENT_STATUSES), ...Object.values(ACCESS_STATUSES), OVERDUE];
  assert.equal(all.length, tokens.status.length, "one mapping per approved status");
  for (const def of all) {
    const approved = byKey.get(def.key);
    assert.ok(approved, `${def.key} is in the approved dictionary`);
    assert.equal(def.tone, approved.tone, `${def.key} tone`);
    assert.equal(def.icon, approved.icon, `${def.key} icon`);
    assert.equal(def.approvedTrLabel, approved.tr, `${def.key} TR label`);
  }
});

test("owner decision: Active and ReadyForReview are info with play and eye icons", () => {
  assert.deepEqual([COLLECTION_STATUSES.active.tone, COLLECTION_STATUSES.active.icon], ["info", "play"]);
  assert.deepEqual([REQUIREMENT_STATUSES.ready_for_review.tone, REQUIREMENT_STATUSES.ready_for_review.icon], ["info", "eye"]);
});

test("Overdue is an independent flag, not a collection lifecycle state", () => {
  assert.equal(OVERDUE.key, "Overdue");
  assert.ok(!("overdue" in COLLECTION_STATUSES));
  assert.ok(!("overdue" in REQUIREMENT_STATUSES));
});

test("statusDefinition resolves each kind separately", () => {
  const refs: StatusRef[] = [
    { kind: "collection", status: "active" },
    { kind: "requirement", status: "rejected" },
    { kind: "access", status: "revoked" },
  ];
  assert.deepEqual(refs.map((r) => statusDefinition(r).key), ["Active", "Rejected", "Revoked"]);
});
