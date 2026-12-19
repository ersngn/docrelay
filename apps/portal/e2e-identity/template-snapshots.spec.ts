// T03-T03 snapshot-invariant journeys: story T03's three criteria end to end against the real stack (portal gateway, API,
// PostgreSQL; the identity-e2e job). The UI journeys TJ10–TJ16 (templates.spec.ts) cover what a person does; these check
// what the stack keeps. Every published version, version list, draft and template that must not change is read as the raw
// bytes the portal serves, together with its ETag, and compared byte for byte after each later operation. Synthetic data
// only. Requests are the test's own (X-E2E-Direct) through the portal's gateway, with the session's CSRF token.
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
    return { status: response.status, etag: response.headers.get("etag"), text: await response.text() };
  }, path);
}

/**
 * Every path given, served now (one at a time: the development admission configuration answers parallel reads with 429);
 * compared as a whole so that a failure names the resource that moved.
 */
async function snapshot(page: Page, paths: string[]) {
  const entries: [string, Awaited<ReturnType<typeof served>>][] = [];
  for (const path of paths) {
    const value = await served(page, path);
    expect(value.status, `${path} is readable`).toBe(200);
    entries.push([path, value]);
  }
  return Object.fromEntries(entries);
}

const key = () => `t03t03-${randomUUID()}`;

async function publish(page: Page, workspaceId: string, templateId: string) {
  const tags = { draft: (await storedDraft(page, workspaceId, templateId)).etag, template: (await storedTemplate(page, workspaceId, templateId)).etag };
  const response = await publishDirect(page, workspaceId, templateId, tags, key());
  expect(response.status, "publish").toBe(200);
  return response.body!.id as string;
}

async function openDraft(page: Page, workspaceId: string, templateId: string) {
  const response = await gateway(page, "POST", `${templatesPath(workspaceId)}/${templateId}/draft`, { key: key(), ifMatch: (await storedTemplate(page, workspaceId, templateId)).etag });
  expect(response.status, "create draft").toBe(201);
  return response.body!.id as string;
}

/** Replaces the open draft's fields with the result of `change` applied to the stored ones. */
async function replaceFields(page: Page, workspaceId: string, templateId: string, change: (fields: Field[]) => Field[]) {
  const draft = await storedDraft(page, workspaceId, templateId);
  const response = await gateway(page, "PUT", `${templatesPath(workspaceId)}/${templateId}/draft`, { body: { fields: change(draft.body.fields as Field[]) }, ifMatch: draft.etag });
  expect(response.status, "replace fields").toBe(200);
}

async function patch(page: Page, workspaceId: string, templateId: string, body: { name?: string; description?: string }) {
  const response = await gateway(page, "PATCH", `${templatesPath(workspaceId)}/${templateId}`, { body, ifMatch: (await storedTemplate(page, workspaceId, templateId)).etag });
  expect(response.status, `patch ${Object.keys(body).join(", ")}`).toBe(200);
}

const relabel = (from: string, to: string) => (fields: Field[]) => fields.map((f) => (f.label === from ? { ...f, label: to } : f));
const added = (label: string) => (fields: Field[]) => [...fields, { fieldKey: `f_${randomUUID().replaceAll("-", "").slice(0, 12)}`, position: fields.length, type: "short_text", label, isRequired: true, config: { schemaVersion: 1, minLength: 1, maxLength: 120 } }];

test("SJ1 a published version stays byte-identical, with the same ETag, through every later operation on its template (criterion 1)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Immutable Co");
  const base = templatesPath(workspaceId);
  const templateId = await seedTemplate(page, workspaceId, "Audit pack R1", ["Signed NDA", "Insurance certificate"], true, "Revision one");
  const rev1 = await publish(page, workspaceId, templateId);
  const rev1Path = `${base}/${templateId}/versions/${rev1}`;
  const frozen = await snapshot(page, [rev1Path]);
  const unchanged = async (step: string) => expect(await snapshot(page, [rev1Path]), `revision 1 after ${step}`).toEqual(frozen);

  await patch(page, workspaceId, templateId, { name: "Audit pack R2" });
  await unchanged("a rename");
  const rev2 = await openDraft(page, workspaceId, templateId);
  expect(rev2).not.toBe(rev1);
  await unchanged("a new draft");
  await replaceFields(page, workspaceId, templateId, (fields) => added("Bank letter")(relabel("Signed NDA", "Signed NDA (renewed)")(fields.filter((f) => f.label !== "Insurance certificate"))).map((f, position) => ({ ...f, position })));
  await unchanged("a field replace in the new draft");
  await patch(page, workspaceId, templateId, { description: "Revision two" });
  await unchanged("a description edit");
  expect(await publish(page, workspaceId, templateId)).toBe(rev2);
  await unchanged("publishing revision 2");

  // No route reaches a published version: the draft routes answer 404 once nothing is open, whatever tag is sent.
  expect((await gateway(page, "GET", `${base}/${templateId}/draft`)).status).toBe(404);
  expect((await gateway(page, "PUT", `${base}/${templateId}/draft`, { body: { fields: [] }, ifMatch: frozen[rev1Path]!.etag! })).status).toBe(404);
  await unchanged("a replace aimed at it");

  // Both revisions are listed, newest first, each exactly as served on its own.
  const rev2Path = `${base}/${templateId}/versions/${rev2}`;
  const listPath = `${base}/${templateId}/versions`;
  const history = await snapshot(page, [rev2Path, listPath]);
  const items = (JSON.parse(history[listPath]!.text) as { items: unknown[] }).items;
  expect(items).toEqual([JSON.parse(history[rev2Path]!.text), JSON.parse(frozen[rev1Path]!.text)]);
  expect((items[1] as { fields: Field[] }).fields.map((f) => f.label)).toEqual(["Signed NDA", "Insurance certificate"]);

  expect((await gateway(page, "POST", `${base}/${templateId}/archive`, { key: key(), ifMatch: (await storedTemplate(page, workspaceId, templateId)).etag })).status).toBe(200);
  await unchanged("archive");
  expect((await gateway(page, "POST", `${base}/${templateId}/duplicate`, { key: key() })).status).toBe(201);
  await unchanged("a duplicate");
  expect(await snapshot(page, [rev2Path, listPath]), "revision 2 and the list after archive and duplicate").toEqual(history);
});

test("SJ2 a copy is an independent draft of the latest revision: editing or publishing either never changes the other (criterion 2)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Kopya Ltd");
  const base = templatesPath(workspaceId);
  const sourceId = await seedTemplate(page, workspaceId, "Tedarikçi seti", ["Vergi levhası", "İmza sirküleri"], true, "İlk sürüm");
  const rev1 = await publish(page, workspaceId, sourceId);
  const draftId = await openDraft(page, workspaceId, sourceId);
  await replaceFields(page, workspaceId, sourceId, added("Faaliyet belgesi"));
  await patch(page, workspaceId, sourceId, { description: "Taslak açıklaması" });
  const sourcePaths = [`${base}/${sourceId}`, `${base}/${sourceId}/draft`, `${base}/${sourceId}/versions/${rev1}`, `${base}/${sourceId}/versions`];
  const source = await snapshot(page, sourcePaths);
  const sourceDraft = JSON.parse(source[`${base}/${sourceId}/draft`]!.text) as { fields: Field[] };

  const duplicated = await gateway(page, "POST", `${base}/${sourceId}/duplicate`, { key: key() });
  expect(duplicated.status).toBe(201);
  const copyId = duplicated.body!.id as string;
  expect(duplicated.location).toBe(`/api/v1/workspaces/${workspaceId}/templates/${copyId}`);
  expect(await snapshot(page, sourcePaths), "the source after the duplicate").toEqual(source);

  // The copy: a new draft-only template holding the open draft's fields (keys and configuration included) and description.
  const copy = await storedTemplate(page, workspaceId, copyId);
  expect(copy.body).toMatchObject({ name: "Tedarikçi seti", description: "Taslak açıklaması", status: "draft", latestPublishedVersionId: null });
  const copyDraft = await storedDraft(page, workspaceId, copyId);
  expect(copyDraft.body).toMatchObject({ templateId: copyId, revision: 1, published: false });
  expect([rev1, draftId]).not.toContain(copyDraft.body.id);
  expect(copyDraft.body.fields).toEqual(sourceDraft.fields);
  expect(((await gateway(page, "GET", `${base}/${copyId}/versions`)).body!.items as unknown[]).length).toBe(0);

  // Editing and publishing the copy leaves the source as it was.
  await replaceFields(page, workspaceId, copyId, relabel("Vergi levhası", "Vergi levhası (güncel)"));
  await patch(page, workspaceId, copyId, { name: "Kopya seti" });
  const copyRev1 = await publish(page, workspaceId, copyId);
  expect(await snapshot(page, sourcePaths), "the source after the copy was edited and published").toEqual(source);

  // Editing and publishing the source leaves the copy as it was.
  const copyPaths = [`${base}/${copyId}`, `${base}/${copyId}/versions/${copyRev1}`, `${base}/${copyId}/versions`];
  const copied = await snapshot(page, copyPaths);
  await replaceFields(page, workspaceId, sourceId, relabel("İmza sirküleri", "İmza beyannamesi"));
  expect(await publish(page, workspaceId, sourceId)).toBe(draftId);
  await patch(page, workspaceId, sourceId, { name: "Tedarikçi seti v2" });
  expect(await snapshot(page, copyPaths), "the copy after the source was edited and published").toEqual(copied);
  expect((JSON.parse(copied[`${base}/${copyId}/versions/${copyRev1}`]!.text) as { fields: Field[] }).fields.map((f) => f.label)).toEqual(["Vergi levhası (güncel)", "İmza sirküleri", "Faaliyet belgesi"]);
});

test("SJ3 archive freezes the template and its open draft but keeps every published version and the history readable and unchanged; other tenants cannot read them (criterion 3)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "en", "History Ltd");
  const base = templatesPath(workspaceId);
  const templateId = await seedTemplate(page, workspaceId, "Legacy pack", ["Passport copy"]);
  const rev1 = await publish(page, workspaceId, templateId);
  await openDraft(page, workspaceId, templateId);
  await replaceFields(page, workspaceId, templateId, added("Proof of address"));
  const rev2 = await publish(page, workspaceId, templateId);
  await openDraft(page, workspaceId, templateId);
  await replaceFields(page, workspaceId, templateId, added("Utility bill"));
  const history = [`${base}/${templateId}/versions/${rev1}`, `${base}/${templateId}/versions/${rev2}`, `${base}/${templateId}/versions`, `${base}/${templateId}/draft`];
  const before = await snapshot(page, history);

  const archived = await gateway(page, "POST", `${base}/${templateId}/archive`, { key: key(), ifMatch: (await storedTemplate(page, workspaceId, templateId)).etag });
  expect(archived.status).toBe(200);
  expect(archived.body).toMatchObject({ status: "archived", latestPublishedVersionId: rev2 });
  expect(await snapshot(page, history), "versions, history and the open draft after archive").toEqual(before);
  const templatePath = `${base}/${templateId}`;
  const frozen = await snapshot(page, [...history, templatePath]);

  // The open draft is frozen (the writes TJ14 does not try): replace, publish with current tags, description.
  const template = await storedTemplate(page, workspaceId, templateId);
  const draft = await storedDraft(page, workspaceId, templateId);
  const writes = [
    await gateway(page, "PUT", `${base}/${templateId}/draft`, { body: { fields: [] }, ifMatch: draft.etag }),
    await publishDirect(page, workspaceId, templateId, { draft: draft.etag, template: template.etag }, key()),
    await gateway(page, "PATCH", `${base}/${templateId}`, { body: { description: "Changed" }, ifMatch: template.etag }),
  ];
  expect(writes.map((w) => `${w.status} ${String(w.body?.code)}`)).toEqual(["409 STATE_CONFLICT", "409 STATE_CONFLICT", "409 STATE_CONFLICT"]);
  expect(await snapshot(page, [...history, templatePath]), "everything after the refused writes").toEqual(frozen);

  // References stay valid only inside the workspace: another tenant gets 404 for the same version ids, in either workspace.
  const strangerContext = await browser.newContext();
  await asClient(strangerContext, testInfo, "stranger");
  const stranger = await strangerContext.newPage();
  const elsewhere = await ownerWithWorkspace(stranger, "en", "Outside Inc");
  for (const workspace of [workspaceId, elsewhere.workspaceId]) {
    const reads = [];
    for (const path of [`versions/${rev1}`, `versions/${rev2}`, "versions"]) reads.push(await gateway(stranger, "GET", `${templatesPath(workspace)}/${templateId}/${path}`));
    expect(reads.map((r) => `${r.status} ${String(r.body?.code)}`)).toEqual(["404 NOT_FOUND", "404 NOT_FOUND", "404 NOT_FOUND"]);
  }
  await strangerContext.close();
});
