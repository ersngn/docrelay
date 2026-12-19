// T03-T03 snapshot-invariant journey: what the deployed stack (portal gateway, API host, PostgreSQL; the identity-e2e job)
// serves for published template snapshots. The invariants themselves are proven in process against real PostgreSQL by the
// T03-T01 matrix (IMM-5 byte identity with the stored rows, ARC-2 archive, DUP-1..8 duplicate) and the UI by TJ10–TJ16;
// this journey adds only the stack path: published versions and the history read through the portal keep their exact
// bytes and ETags across later publish, archive and duplicate, and another tenant cannot read them. Synthetic data only.
// Requests are the test's own (X-E2E-Direct) through the portal's gateway, with the session's CSRF token.
import { randomUUID } from "node:crypto";

import { expect, test, type Page } from "@playwright/test";

import { NEEDS_STACK, asClient, gateway, ownerWithWorkspace } from "./contacts-support.ts";
import { publishDirect, seedTemplate, storedDraft, storedTemplate, templatesPath, type ApiField } from "./templates-support.ts";

test.skip(NEEDS_STACK, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");

type Field = ApiField & { config: unknown };

/** One resource exactly as the portal serves it: status, ETag and the body's bytes (as text). */
async function served(page: Page, path: string) {
  return page.evaluate(async (path) => {
    const response = await fetch(path, { headers: { Accept: "application/json", "X-E2E-Direct": "1" }, credentials: "same-origin" });
    return { status: response.status, etag: response.headers.get("etag"), language: response.headers.get("content-language"), text: await response.text() };
  }, path);
}

/**
 * Every path given, served now, one at a time (the portal gateway allows one gated Templates read in flight per session and
 * answers a second with 429; that is the client rule, not a setting). Every single resource must carry a strong ETag, so
 * that "the same ETag" is never null against null; the version list carries none (contract). Compared as a whole so that
 * a failure names the resource that moved.
 */
async function snapshot(page: Page, paths: string[]) {
  const entries: [string, Awaited<ReturnType<typeof served>>][] = [];
  for (const path of paths) {
    const value = await served(page, path);
    expect(value.status, `${path} is readable`).toBe(200);
    if (!path.endsWith("/versions")) expect(value.etag, `${path} carries a strong ETag`).toMatch(/^"[^"]+"$/);
    entries.push([path, value]);
  }
  return Object.fromEntries(entries);
}

const newKey = () => `t03t03-${randomUUID()}`;

async function publish(page: Page, workspaceId: string, templateId: string) {
  const tags = { draft: (await storedDraft(page, workspaceId, templateId)).etag, template: (await storedTemplate(page, workspaceId, templateId)).etag };
  const response = await publishDirect(page, workspaceId, templateId, tags, newKey());
  expect(response.status, "publish").toBe(200);
  return response.body!.id as string;
}

async function openDraft(page: Page, workspaceId: string, templateId: string) {
  const response = await gateway(page, "POST", `${templatesPath(workspaceId)}/${templateId}/draft`, { key: newKey(), ifMatch: (await storedTemplate(page, workspaceId, templateId)).etag });
  expect(response.status, "create draft").toBe(201);
  return response.body!.id as string;
}

/** Replaces the open draft's fields with the result of `change` applied to the stored ones. */
async function replaceFields(page: Page, workspaceId: string, templateId: string, change: (fields: Field[]) => Field[]) {
  const draft = await storedDraft(page, workspaceId, templateId);
  const response = await gateway(page, "PUT", `${templatesPath(workspaceId)}/${templateId}/draft`, { body: { fields: change(draft.body.fields as Field[]) }, ifMatch: draft.etag });
  expect(response.status, "replace fields").toBe(200);
}

const relabel = (from: string, to: string) => (fields: Field[]) => fields.map((f) => (f.label === from ? { ...f, label: to } : f));
const added = (label: string) => (fields: Field[]) => [...fields, { fieldKey: `f_${randomUUID().replaceAll("-", "").slice(0, 12)}`, position: fields.length, type: "short_text", label, isRequired: true, config: { schemaVersion: 1, minLength: 1, maxLength: 120 } }];

test("SJ1 through the portal, published versions and the history keep their exact bytes and ETags across later publish, archive and duplicate; another tenant gets 404 (criteria 1, 3)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Snapshot Stack Ltd");
  const base = templatesPath(workspaceId);
  const templateId = await seedTemplate(page, workspaceId, "Audit pack", ["Signed NDA", "Insurance certificate"]);
  const rev1 = await publish(page, workspaceId, templateId);
  const rev1Path = `${base}/${templateId}/versions/${rev1}`;
  const frozen = await snapshot(page, [rev1Path]);

  // A new draft and a field replace in it: revision 1 is still served as published.
  const rev2 = await openDraft(page, workspaceId, templateId);
  expect(rev2).not.toBe(rev1);
  await replaceFields(page, workspaceId, templateId, (fields) => added("Bank letter")(relabel("Signed NDA", "Signed NDA (renewed)")(fields)));
  expect(await snapshot(page, [rev1Path]), "revision 1 after a new draft and a replace").toEqual(frozen);
  expect(await publish(page, workspaceId, templateId)).toBe(rev2);
  await openDraft(page, workspaceId, templateId);
  await replaceFields(page, workspaceId, templateId, added("Utility bill"));

  // The history lists both revisions newest first, each item exactly as served on its own.
  const rev2Path = `${base}/${templateId}/versions/${rev2}`;
  const listPath = `${base}/${templateId}/versions`;
  const history = [rev1Path, rev2Path, listPath, `${base}/${templateId}/draft`];
  const before = await snapshot(page, history);
  expect(before[rev1Path]).toEqual(frozen[rev1Path]);
  expect((JSON.parse(before[listPath]!.text) as { items: unknown[] }).items).toEqual([JSON.parse(before[rev2Path]!.text), JSON.parse(before[rev1Path]!.text)]);

  // Archive (with an open draft) and a duplicate: every reference is served unchanged; the pointer stays on revision 2.
  const archived = await gateway(page, "POST", `${base}/${templateId}/archive`, { key: newKey(), ifMatch: (await storedTemplate(page, workspaceId, templateId)).etag });
  expect(archived.status).toBe(200);
  expect(archived.body).toMatchObject({ status: "archived", latestPublishedVersionId: rev2 });
  expect(await snapshot(page, history), "versions, history and the frozen draft after archive").toEqual(before);
  expect((await gateway(page, "POST", `${base}/${templateId}/duplicate`, { key: newKey() })).status).toBe(201);
  expect(await snapshot(page, history), "versions, history and the frozen draft after a duplicate").toEqual(before);

  // Another tenant, through this workspace's address with real version ids: 404 NOT_FOUND decided by the API. The gateway's
  // own 404 has the same code, so the API's Content-Language (which the gateway never sets) proves where it came from.
  const strangerContext = await browser.newContext();
  try {
    await asClient(strangerContext, testInfo, "stranger");
    const stranger = await strangerContext.newPage();
    await ownerWithWorkspace(stranger, "en", "Outside Inc");
    const reads = [];
    for (const path of [rev1Path, rev2Path, listPath]) {
      const read = await served(stranger, path);
      reads.push(`${read.status} ${String((JSON.parse(read.text) as { code?: string }).code)} ${String(read.language)}`);
    }
    expect(reads).toEqual(["404 NOT_FOUND en", "404 NOT_FOUND en", "404 NOT_FOUND en"]);
  } finally {
    await strangerContext.close();
  }
});
