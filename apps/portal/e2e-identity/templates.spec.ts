// T02-T03 real journeys: the template library and builder (BUS-11, BUS-12) against the real API, PostgreSQL and the portal
// gateway (the identity-e2e stack; the job gives the API the approved development admission configuration). Story T02
// criteria 1–3 end to end, and the T02-T02 deferrals R-1 (bodies the UI never sends) and R-2 (the guard and the component
// flows that need a verified session). Every response the UI handles comes from the real API: where a journey needs a
// state the UI cannot produce (a duplicate key, a cut-off answer), the browser rewrites the UI's own request or truncates
// the real answer after the API has done its work (Playwright route), never invents one.
import { randomUUID } from "node:crypto";

import { expect, test, type Browser, type Page, type TestInfo } from "@playwright/test";

import { access } from "../lib/i18n/messages/access.ts";
import { NEEDS_STACK, activatedAccount, asClient, fixture, gateway, noOverflow, ownerWithWorkspace, shot, signIn, type Locale } from "./contacts-support.ts";
import {
  addRequirement,
  card,
  cardLabels,
  copyOf,
  createdId,
  cutNextAnswer,
  expectNotice,
  openNewTemplate,
  actionDialog,
  openTemplate,
  publishDirect,
  rawGateway,
  recordActions,
  save,
  seedTemplate,
  storedDraft,
  storedTemplate,
  templatesPath,
} from "./templates-support.ts";

test.skip(NEEDS_STACK, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");
test.use({ timezoneId: "Europe/Istanbul" });

/** A second signed-in person in the same workspace, in their own browser context (their own session). */
async function colleague(browser: Browser, testInfo: TestInfo, workspaceId: string, role: "member" | "viewer", locale: Locale) {
  const context = await browser.newContext();
  await asClient(context, testInfo, role);
  const page = await context.newPage();
  const address = await activatedAccount(page, locale);
  expect(fixture("add-member", address, workspaceId, role)).toBe("1");
  await signIn(page, locale, address);
  await page.waitForURL(new RegExp(`/${locale}/(w/|workspaces)`));
  return { context, page };
}

/** The same account signed in again in a new browser context: a second, independent session. */
async function secondSession(browser: Browser, testInfo: TestInfo, address: string, locale: Locale) {
  const context = await browser.newContext();
  await asClient(context, testInfo, "second-session");
  const page = await context.newPage();
  await signIn(page, locale, address);
  await page.waitForURL(new RegExp(`/${locale}/(w/|workspaces)`));
  return { context, page };
}

test("TJ1 [tr] a template created with requirements is stored and reopens unchanged in a later session (criterion 1)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo);
  const { address, workspaceId } = await ownerWithWorkspace(page, "tr", "Şablon Atölyesi");
  const { t } = copyOf("tr");
  await openNewTemplate(page, "tr", workspaceId);
  await page.locator("[data-template-name-input]").fill("Müşteri kabul paketi");
  await page.locator("[data-template-description-input]").fill("Yeni müşteriler için belgeler");
  await addRequirement(page, "tr", "Vergi levhası", "file");
  await addRequirement(page, "tr", "İletişim adı");
  const writes: string[] = [];
  page.on("request", (request) => {
    if (request.url().includes("/templates") && request.method() !== "GET" && !request.headers()["x-e2e-direct"]) writes.push(request.method());
  });
  await save(page);
  await expectNotice(page, "success", t.builder.created);
  const templateId = await createdId(page);
  expect(writes, "one createTemplate carries the initial fields; nothing else is written").toEqual(["POST"]);

  // Stored as sent: positions 0…n−1.
  const draft = await storedDraft(page, workspaceId, templateId);
  expect(draft.body.fields.map((f) => [f.position, f.type, f.label])).toEqual([[0, "file", "Vergi levhası"], [1, "short_text", "İletişim adı"]]);
  expect((await storedTemplate(page, workspaceId, templateId)).body).toMatchObject({ name: "Müşteri kabul paketi", description: "Yeni müşteriler için belgeler", status: "draft" });

  // The library lists it with its status and description; the name search finds it and hides a non-matching one.
  await seedTemplate(page, workspaceId, "Tedarikçi dosyası", ["Sözleşme"]);
  await page.goto(`/tr/w/${workspaceId}/templates`);
  await expect(page.locator("[data-template-card]")).toHaveCount(2);
  const listed = page.locator("[data-template-card]").filter({ hasText: "Müşteri kabul paketi" });
  await expect(listed).toContainText(t.status.draft);
  await expect(listed).toContainText("Yeni müşteriler için belgeler");
  const searched = page.waitForResponse((r) => r.request().method() === "GET" && new URL(r.url()).searchParams.get("search") === "kabul");
  await page.locator("input[data-template-search]").fill("kabul");
  expect((await searched).status()).toBe(200);
  await expect(page.locator("[data-template-card]")).toHaveCount(1);
  await expect(page.locator("[data-template-card] [data-template-name]")).toHaveText("Müşteri kabul paketi");
  await shot(page, testInfo, "tr-library");

  // A later, independent session reopens the same draft unchanged.
  const later = await secondSession(browser, testInfo, address, "tr");
  await later.page.goto(`/tr/w/${workspaceId}/templates`);
  await later.page.locator("[data-template-card]").filter({ hasText: "Müşteri kabul paketi" }).locator("[data-template-edit]").click();
  await expect(later.page.locator("[data-template-name-input]")).toHaveValue("Müşteri kabul paketi");
  await expect(later.page.locator("[data-template-description-input]")).toHaveValue("Yeni müşteriler için belgeler");
  expect(await cardLabels(later.page)).toEqual(["Vergi levhası", "İletişim adı"]);
  await shot(later.page, testInfo, "tr-builder");
  await later.context.close();
});

test("TJ2 [en] reorder by keyboard, duplicate and remove: keys stay unique, positions contiguous, the order persists (criteria 1, 2)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Ordering Studio");
  const { t, list } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Supplier onboarding", ["Trade licence", "Bank letter", "Contact name"]);
  const before = await storedDraft(page, workspaceId, templateId);
  await openTemplate(page, "en", workspaceId, templateId);

  // Keyboard only: focus "Move down" on the first card and press Enter; the move is announced and focus stays on the card.
  await card(page, "Trade licence").getByRole("button", { name: list.moveDown("Trade licence") }).focus();
  await page.keyboard.press("Enter");
  await expect(page.locator("[data-requirement-announcement]")).toHaveText(list.announceMoved(2, 3));
  await expect(card(page, "Trade licence").locator(":focus")).toHaveCount(1);
  expect(await cardLabels(page)).toEqual(["Bank letter", "Trade licence", "Contact name"]);

  await card(page, "Contact name").getByRole("button", { name: list.duplicate("Contact name") }).click();
  await card(page, "Bank letter").getByRole("button", { name: list.remove("Bank letter") }).click();
  await page.locator("[data-requirement-remove-confirm]").click();
  await expect.poll(() => cardLabels(page)).toEqual(["Trade licence", "Contact name", "Contact name"]);
  await save(page);
  await expectNotice(page, "success", t.builder.saved);

  const after = await storedDraft(page, workspaceId, templateId);
  expect(after.body.fields.map((f) => [f.position, f.label])).toEqual([[0, "Trade licence"], [1, "Contact name"], [2, "Contact name"]]);
  const keys = after.body.fields.map((f) => f.fieldKey);
  expect(new Set(keys).size).toBe(3);
  const originalKey = (label: string) => before.body.fields.find((f) => f.label === label)!.fieldKey;
  expect(keys.slice(0, 2)).toEqual([originalKey("Trade licence"), originalKey("Contact name")]);
  expect(keys).not.toContain(originalKey("Bank letter"));
  expect(after.etag).not.toBe(before.etag);

  await page.reload();
  await expect.poll(() => cardLabels(page)).toEqual(["Trade licence", "Contact name", "Contact name"]);
  await page.setViewportSize({ width: 390, height: 844 });
  expect(await noOverflow(page)).toBe(true);
  await shot(page, testInfo, "en-builder-390");
});

test("TJ3 [en] a duplicate field key reaches the real API and its 422 is shown on the card; nothing is stored (criterion 2)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Keys Ltd");
  const { t, list } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Key check", ["First", "Second"]);
  const before = await storedDraft(page, workspaceId, templateId);
  await openTemplate(page, "en", workspaceId, templateId);
  await page.locator("[data-template-name-input]").fill("Key check renamed");

  // The UI never sends a duplicate key (duplicates get a new key); the test rewrites the UI's own PUT so the second field
  // repeats the first key. The 422 comes from the API.
  await page.route(/\/templates\/[0-9a-f-]+\/draft$/, async (route) => {
    if (route.request().method() !== "PUT" || route.request().headers()["x-e2e-direct"]) return route.fallback();
    const body = route.request().postDataJSON() as { fields: { fieldKey: string }[] };
    body.fields[1]!.fieldKey = body.fields[0]!.fieldKey;
    await route.continue({ postData: JSON.stringify(body) });
  });
  await card(page, "Second").getByRole("button", { name: list.moveUp("Second") }).click();
  await save(page);
  await expectNotice(page, "error", t.problems.requirements);
  await expect(page.locator("[data-requirement]").nth(1)).toContainText(list.hasProblems);

  // Nothing was stored: neither the fields (the 422) nor the name (metadata is sent only after the fields succeed).
  const after = await storedDraft(page, workspaceId, templateId);
  expect(after.etag).toBe(before.etag);
  expect(after.body.fields.map((f) => f.label)).toEqual(["First", "Second"]);
  expect((await storedTemplate(page, workspaceId, templateId)).body.name).toBe("Key check");
  await shot(page, testInfo, "en-builder-422");
});

test("TJ4 [tr] two people edit one draft: the stale save gets 412, keeps the local copy and reloads the newer version (criterion 3)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Ortak Şablonlar");
  const { t } = copyOf("tr");
  const templateId = await seedTemplate(page, workspaceId, "Kira sözleşmesi", ["Kimlik", "Adres"]);
  const member = await colleague(browser, testInfo, workspaceId, "member", "tr");

  await openTemplate(page, "tr", workspaceId, templateId);
  await openTemplate(member.page, "tr", workspaceId, templateId);

  // The Member (templates.write) saves first.
  await addRequirement(member.page, "tr", "Maaş bordrosu");
  await save(member.page);
  await expectNotice(member.page, "success", t.builder.saved);

  // The Owner's draft ETag is now stale: 412, the local edit stays visible, nothing overwrites the Member's version.
  await addRequirement(page, "tr", "Kefil bilgisi");
  const stale = page.waitForResponse((r) => r.request().method() === "PUT" && /\/draft$/.test(r.url()));
  await save(page);
  expect((await stale).status(), "the stale If-Match is refused with 412 (not 428)").toBe(412);
  await expectNotice(page, "warning", t.failures.versionMismatch);
  expect(await cardLabels(page)).toEqual(["Kimlik", "Adres", "Kefil bilgisi"]);
  expect((await storedDraft(page, workspaceId, templateId)).body.fields.map((f) => f.label)).toEqual(["Kimlik", "Adres", "Maaş bordrosu"]);
  await shot(page, testInfo, "tr-builder-412");

  await page.locator("[data-reload]").click();
  await expect.poll(() => cardLabels(page)).toEqual(["Kimlik", "Adres", "Maaş bordrosu"]);
  await addRequirement(page, "tr", "Kefil bilgisi");
  await save(page);
  await expectNotice(page, "success", t.builder.saved);
  expect((await storedDraft(page, workspaceId, templateId)).body.fields.map((f) => f.label)).toEqual(["Kimlik", "Adres", "Maaş bordrosu", "Kefil bilgisi"]);
  await member.context.close();
});

test("TJ5 [en] a partial save: the fields are saved, the stale name is refused (412) and reported exactly (criterion 3)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo);
  const { address, workspaceId } = await ownerWithWorkspace(page, "en", "Partial Co");
  const { t } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Audit pack", ["Ledger"]);
  await openTemplate(page, "en", workspaceId, templateId);

  // Another session renames the template (the template ETag changes; the draft ETag does not).
  const other = await secondSession(browser, testInfo, address, "en");
  await openTemplate(other.page, "en", workspaceId, templateId);
  await other.page.locator("[data-template-name-input]").fill("Audit pack 2027");
  await save(other.page);
  await expectNotice(other.page, "success", t.builder.saved);

  // This session changes both: the fields go first and are saved; the name meets 412 and is kept locally.
  await addRequirement(page, "en", "Invoices");
  await page.locator("[data-template-name-input]").fill("Audit pack (EN)");
  const fieldsSaved = page.waitForResponse((r) => r.request().method() === "PUT" && /\/draft$/.test(r.url()));
  const metadataRefused = page.waitForResponse((r) => r.request().method() === "PATCH");
  await save(page);
  expect((await fieldsSaved).status()).toBe(200);
  expect((await metadataRefused).status(), "the stale template If-Match is refused with 412").toBe(412);
  await expectNotice(page, "warning", t.failures.partialTitle);
  await expect(page.locator("[data-notice]")).toContainText(t.failures.partial);
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Audit pack (EN)");
  expect((await storedDraft(page, workspaceId, templateId)).body.fields.map((f) => f.label)).toEqual(["Ledger", "Invoices"]);
  expect((await storedTemplate(page, workspaceId, templateId)).body.name).toBe("Audit pack 2027");
  await shot(page, testInfo, "en-builder-partial");

  // Reload shows the stored state; the requirements are not lost.
  await page.locator("[data-reload]").click();
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Audit pack 2027");
  await expect.poll(() => cardLabels(page)).toEqual(["Ledger", "Invoices"]);
  await other.context.close();
});

test("TJ6 [en] authorization: a Viewer reads the library but cannot open the builder or write; other workspaces are not found (criterion 3)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Readers Ltd");
  const { t } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Read-only pack", ["Passport copy"]);
  const viewer = await colleague(browser, testInfo, workspaceId, "viewer", "en");

  await viewer.page.goto(`/en/w/${workspaceId}/templates`);
  await expect(viewer.page.locator("[data-template-card]").filter({ hasText: "Read-only pack" })).toBeVisible();
  await expect(viewer.page.locator("[data-new-template], [data-template-edit]")).toHaveCount(0);
  await shot(viewer.page, testInfo, "en-library-viewer");
  for (const path of [`/en/w/${workspaceId}/templates/new`, `/en/w/${workspaceId}/templates/${templateId}/edit`]) {
    await viewer.page.goto(path);
    await expect(viewer.page.getByRole("heading", { level: 1, name: access.en.denied.business.forbidden.title })).toBeVisible();
    await expect(viewer.page.locator("[data-template-builder]")).toHaveCount(0);
  }

  // Hiding is not the guarantee: the API refuses every write and the draft read (templates.write) to a Viewer.
  const base = templatesPath(workspaceId);
  const template = await storedTemplate(page, workspaceId, templateId);
  const draft = await storedDraft(page, workspaceId, templateId);
  const refused = [
    await gateway(viewer.page, "POST", base, { body: { name: "Nope", fields: [] }, key: `t02t03-viewer-${templateId}` }),
    await gateway(viewer.page, "PATCH", `${base}/${templateId}`, { body: { name: "Nope" }, ifMatch: template.etag }),
    await gateway(viewer.page, "PUT", `${base}/${templateId}/draft`, { body: { fields: [] }, ifMatch: draft.etag }),
    await gateway(viewer.page, "GET", `${base}/${templateId}/draft`),
  ];
  expect(refused.map((r) => r.status)).toEqual([403, 403, 403, 403]);
  expect(refused.every((r) => r.body?.code === "FORBIDDEN")).toBe(true);
  expect((await gateway(viewer.page, "GET", `${base}/${templateId}`)).status).toBe(200);
  // Nothing changed: the draft, the template and the template count are as before the refused writes.
  expect((await storedDraft(page, workspaceId, templateId)).etag).toBe(draft.etag);
  expect((await storedTemplate(page, workspaceId, templateId)).etag).toBe(template.etag);
  expect(((await gateway(page, "GET", base)).body!.items as unknown[]).length).toBe(1);

  // Another tenant: neither its pages nor this workspace's template ids are reachable.
  const strangerContext = await browser.newContext();
  await asClient(strangerContext, testInfo, "stranger");
  const stranger = await strangerContext.newPage();
  const elsewhere = await ownerWithWorkspace(stranger, "en", "Elsewhere Inc");
  expect((await gateway(stranger, "GET", `${base}/${templateId}`)).status).toBe(404);
  expect((await gateway(stranger, "GET", `${templatesPath(elsewhere.workspaceId)}/${templateId}`)).status).toBe(404);
  expect((await stranger.goto(`/en/w/${workspaceId}/templates`))?.status()).toBe(404);
  // Cross-tenant writes with the victim's real ETags, through the victim's workspace and the stranger's own: 404, unchanged.
  for (const workspace of [workspaceId, elsewhere.workspaceId]) {
    const crossed = [
      await gateway(stranger, "PUT", `${templatesPath(workspace)}/${templateId}/draft`, { body: { fields: [] }, ifMatch: draft.etag }),
      await gateway(stranger, "PATCH", `${templatesPath(workspace)}/${templateId}`, { body: { name: "Taken" }, ifMatch: template.etag }),
    ];
    expect(crossed.map((r) => r.status)).toEqual([404, 404]);
  }
  expect((await storedDraft(page, workspaceId, templateId)).etag).toBe(draft.etag);
  expect((await storedTemplate(page, workspaceId, templateId)).etag).toBe(template.etag);
  await stranger.goto(`/en/w/${elsewhere.workspaceId}/templates/${templateId}/edit`);
  await expect(stranger.getByText(t.failures.notFound)).toBeVisible();
  await Promise.all([viewer.context.close(), strangerContext.close()]);
});

test("TJ7 [tr] cut-off answers are never success: a load offers a retry, a save asks for a reload, a create is not repeated", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Kesik Yanıt A.Ş.");
  const { t } = copyOf("tr");
  const draftUrl = /\/api\/v1\/workspaces\/[0-9a-f-]+\/templates\/[0-9a-f-]+\/draft$/;

  // Create: the API creates the template but the answer is cut off. The UI does not claim success; the same request
  // (same Idempotency-Key) sent again replays the first result, so exactly one template exists.
  const cutCreate = await cutNextAnswer(page, /\/api\/v1\/workspaces\/[0-9a-f-]+\/templates$/, "POST");
  await openNewTemplate(page, "tr", workspaceId);
  await page.locator("[data-template-name-input]").fill("Tek şablon");
  await addRequirement(page, "tr", "Ruhsat");
  await save(page);
  await expectNotice(page, "error", t.failures.ambiguousCreate);
  expect(cutCreate()).toBe(true);
  expect(page.url()).toMatch(/\/templates\/new$/);
  await save(page);
  await expectNotice(page, "success", t.builder.created);
  const templateId = await createdId(page);
  const listed = await gateway(page, "GET", templatesPath(workspaceId));
  expect((listed.body!.items as { id: string }[]).map((i) => i.id)).toEqual([templateId]);

  // Load: the draft's answer is cut off; the builder says so and offers a retry, which loads the stored draft.
  const cutLoad = await cutNextAnswer(page, draftUrl, "GET");
  await page.reload();
  await expect(page.getByText(t.failures.incomplete)).toBeVisible();
  await expect(page.locator("[data-template-name-input]")).toHaveCount(0);
  expect(cutLoad()).toBe(true);
  await page.locator("[data-retry]").click();
  await expect.poll(() => cardLabels(page)).toEqual(["Ruhsat"]);

  // Save: the API stores the fields but the answer is cut off. The UI does not claim success; saving again meets 412
  // (the draft changed) and a reload shows what was stored.
  const cutSave = await cutNextAnswer(page, draftUrl, "PUT");
  await addRequirement(page, "tr", "İmza sirküleri");
  await save(page);
  await expectNotice(page, "error", t.failures.ambiguousSave);
  expect(cutSave()).toBe(true);
  expect((await storedDraft(page, workspaceId, templateId)).body.fields.map((f) => f.label)).toEqual(["Ruhsat", "İmza sirküleri"]);
  await save(page);
  await expectNotice(page, "warning", t.failures.versionMismatch);
  await page.locator("[data-reload]").click();
  await expect.poll(() => cardLabels(page)).toEqual(["Ruhsat", "İmza sirküleri"]);
  await expect(page.locator("[data-notice]")).toHaveCount(0);
});

test("TJ8 [en] unsaved changes: leaving through a link asks first, closing asks the browser, a saved builder leaves freely (R-2)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Guarded Ltd");
  const { t } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Guarded pack", ["Licence"]);
  await openTemplate(page, "en", workspaceId, templateId);
  await page.locator("[data-template-name-input]").fill("Guarded pack (edited)");

  await page.locator("[data-back]").click();
  const dialog = page.getByRole("dialog", { name: t.builder.unsavedTitle });
  await expect(dialog).toBeVisible();
  await shot(page, testInfo, "en-unsaved-dialog");
  await page.locator("[data-unsaved-stay]").click();
  await expect(dialog).toHaveCount(0);
  expect(page.url()).toMatch(/\/edit$/);
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Guarded pack (edited)");

  // Closing the tab: the browser's own confirmation (beforeunload); dismissing it keeps the page and the edit.
  const asked = page.waitForEvent("dialog").then(async (prompt) => {
    expect(prompt.type()).toBe("beforeunload");
    await prompt.dismiss();
  });
  await page.close({ runBeforeUnload: true });
  await asked;
  expect(page.isClosed()).toBe(false);
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Guarded pack (edited)");

  await page.locator("[data-back]").click();
  await page.locator("[data-unsaved-leave]").click();
  await page.waitForURL(new RegExp(`/en/w/${workspaceId}/templates$`));
  expect((await storedTemplate(page, workspaceId, templateId)).body.name).toBe("Guarded pack");

  // Saved: no prompt.
  await openTemplate(page, "en", workspaceId, templateId);
  await page.locator("[data-template-name-input]").fill("Guarded pack 2");
  await save(page);
  await expectNotice(page, "success", t.builder.saved);
  await page.locator("[data-back]").click();
  await page.waitForURL(new RegExp(`/en/w/${workspaceId}/templates$`));
});

test("TJ9 [en] bodies the UI never sends (wrong media type, metadata one byte over its bound) are refused by the API through the portal (R-1)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Bodies Ltd");
  const templateId = await seedTemplate(page, workspaceId, "Body checks", ["One"]);
  const base = templatesPath(workspaceId);
  const template = await storedTemplate(page, workspaceId, templateId);
  const draft = await storedDraft(page, workspaceId, templateId);

  // R-3 (T02-T02 §10): such bodies could also surface as the gateway's 400 or a 503 depending on undici timing; locally
  // 30 of 30 runs gave the API's answer. The codes below come only from the API. Never loosen this to accept a 2xx.
  const wrongType = await rawGateway(page, "PUT", `${base}/${templateId}/draft`, { body: JSON.stringify({ fields: [] }), contentType: "text/plain", ifMatch: draft.etag });
  expect(wrongType.status).toBe(400);
  expect(JSON.stringify(wrongType.body)).toContain("INVALID_FORMAT");
  expect(wrongType.cacheControl).toContain("no-store");
  // One byte past the 32 768-byte metadata bound (OD-T02-19 (a)): 400 TOO_LONG from the API's bounded reader.
  const padding = 32_768 + 1 - JSON.stringify({ name: "x", description: "" }).length;
  const oversized = await rawGateway(page, "PATCH", `${base}/${templateId}`, { body: JSON.stringify({ name: "x", description: "y".repeat(padding) }), contentType: "application/json", ifMatch: template.etag });
  expect(oversized.status).toBe(400);
  expect(JSON.stringify(oversized.body)).toContain("TOO_LONG");
  expect(oversized.cacheControl).toContain("no-store");

  expect((await storedDraft(page, workspaceId, templateId)).etag).toBe(draft.etag);
  expect((await storedTemplate(page, workspaceId, templateId)).etag).toBe(template.etag);
});

// ---------------------------------------------------------------------------------------------------------------------
// T03-T02: publish, archive and duplicate in BUS-11/BUS-12 against the real API (T03 design §2, §14; ADR-022). The user
// confirms what they reviewed; refreshed tags are never accepted silently; a retry after a lost answer is the same
// operation. Screenshots are owner-review images (with an axe check), not compared baselines.
// ---------------------------------------------------------------------------------------------------------------------

const action = (page: Page, name: "publish" | "archive" | "duplicate") => page.locator(`[data-template-action="${name}"]`);
const libraryCard = (page: Page, name: string) => page.locator("[data-template-card]").filter({ has: page.locator("[data-template-name]", { hasText: name }) });

test("TJ10 [en] publish: save first, the dialog shows what is published, both reviewed tags go out, later edits need a new draft (T03 criterion 1)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Publishing Co");
  const { t } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Supplier onboarding", ["Tax certificate", "Bank letter"], true, "Documents for new suppliers");
  const sent = recordActions(page);
  await openTemplate(page, "en", workspaceId, templateId);

  // Unsaved changes: the confirmed tags must be those of what is shown, so the user saves first; nothing is sent.
  await addRequirement(page, "en", "Signed contract");
  await action(page, "publish").click();
  await expectNotice(page, "warning", t.actions.saveFirst);
  await expect(actionDialog(page)).toHaveCount(0);
  await save(page);
  await expectNotice(page, "success", t.builder.saved);
  const reviewed = { template: await storedTemplate(page, workspaceId, templateId), draft: await storedDraft(page, workspaceId, templateId) };

  await action(page, "publish").click();
  const dialog = actionDialog(page);
  await expect(dialog).toContainText("Supplier onboarding");
  await expect(dialog.locator("[data-publish-review]")).toContainText("Documents for new suppliers");
  await shot(page, testInfo, "en-publish-confirm");
  const published = page.waitForResponse((r) => r.request().method() === "POST" && /\/draft\/publish$/.test(r.url()));
  await dialog.locator('[data-action-confirm="publish"]').click();
  expect((await published).status()).toBe(200);
  await expectNotice(page, "success", t.actions.published);
  await expect(page.locator("[data-create-draft]")).toBeVisible();
  await shot(page, testInfo, "en-builder-published");

  expect(sent).toEqual([{ path: `${templatesPath(workspaceId)}/${templateId}/draft/publish`, ifMatch: reviewed.draft.etag, templateIfMatch: reviewed.template.etag, key: expect.any(String) }]);
  const stored = (await gateway(page, "GET", `${templatesPath(workspaceId)}/${templateId}`)).body!;
  expect(stored.status).toBe("published");
  expect(stored.latestPublishedVersionId).toBe(reviewed.draft.body.id);
  expect((await gateway(page, "GET", `${templatesPath(workspaceId)}/${templateId}/draft`)).status).toBe(404);

  // Changes go into a new draft (a new version id); the published version stays exactly as published.
  await page.locator("[data-create-draft]").click();
  await expect(page.locator("[data-template-name-input]")).toBeVisible();
  await addRequirement(page, "en", "Insurance");
  await save(page);
  await expectNotice(page, "success", t.builder.saved);
  const next = await storedDraft(page, workspaceId, templateId);
  expect(next.body.id).not.toBe(reviewed.draft.body.id);
  const frozen = await gateway(page, "GET", `${templatesPath(workspaceId)}/${templateId}/versions/${reviewed.draft.body.id}`);
  expect((frozen.body!.fields as { label: string }[]).map((f) => f.label)).toEqual(["Tax certificate", "Bank letter", "Signed contract"]);
  expect(frozen.body!.published).toBe(true);
});

test("TJ11 [en] a template with no required item is not published (422 shown in the dialog); nothing changes", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Optional Ltd");
  const { t } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Optional only", ["Notes"], false);
  await openTemplate(page, "en", workspaceId, templateId);
  const before = await storedDraft(page, workspaceId, templateId);
  await action(page, "publish").click();
  await actionDialog(page).locator('[data-action-confirm="publish"]').click();
  await expect(actionDialog(page)).toContainText(t.actions.needsRequired);
  await expect(actionDialog(page).locator("[data-action-confirm]")).toHaveCount(0);
  await expect(actionDialog(page).locator("[data-action-cancel]")).toBeFocused();
  await shot(page, testInfo, "en-publish-needs-required");
  expect((await storedDraft(page, workspaceId, templateId)).etag).toBe(before.etag);
  expect((await storedTemplate(page, workspaceId, templateId)).body.status).toBe("draft");
});

test("TJ12 [tr] stale versions are never confirmed silently: a pre-check change and a server 412 both ask for a reload and a new review", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo);
  const { address, workspaceId } = await ownerWithWorkspace(page, "tr", "Eşzamanlı A.Ş.");
  const { t } = copyOf("tr");
  const templateId = await seedTemplate(page, workspaceId, "Personel dosyası", ["Kimlik"]);
  const sent = recordActions(page);
  await openTemplate(page, "tr", workspaceId, templateId);
  const other = await secondSession(browser, testInfo, address, "tr");
  const rename = async (name: string) => {
    const current = await storedTemplate(other.page, workspaceId, templateId);
    expect((await gateway(other.page, "PATCH", `${templatesPath(workspaceId)}/${templateId}`, { body: { name }, ifMatch: current.etag })).status).toBe(200);
  };

  // 1. Renamed after the builder loaded: the pre-check sees a different template tag and sends nothing.
  await rename("Personel dosyası 2027");
  await action(page, "publish").click();
  await expect(actionDialog(page)).toContainText("Personel dosyası");
  await actionDialog(page).locator('[data-action-confirm="publish"]').click();
  await expect(actionDialog(page)).toContainText(t.actions.changed);
  await expect(actionDialog(page).locator("[data-load-latest]")).toBeFocused();
  await shot(page, testInfo, "tr-publish-changed");
  expect(sent).toEqual([]);
  await actionDialog(page).locator("[data-load-latest]").click();
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Personel dosyası 2027");

  // 2. Renamed between the pre-check and the request: the API refuses the stale template tag with 412; nothing is published.
  let raced = false;
  await page.route(/\/draft\/publish$/, async (route) => {
    if (!raced && !route.request().headers()["x-e2e-direct"]) {
      raced = true;
      await rename("Personel dosyası (son)");
    }
    return route.fallback();
  });
  const refused = page.waitForResponse((r) => r.request().method() === "POST" && /\/draft\/publish$/.test(r.url()));
  await action(page, "publish").click();
  await actionDialog(page).locator('[data-action-confirm="publish"]').click();
  expect((await refused).status()).toBe(412);
  await expect(actionDialog(page)).toContainText(t.actions.changed);
  expect((await storedTemplate(page, workspaceId, templateId)).body.status).toBe("draft");
  await actionDialog(page).locator("[data-load-latest]").click();
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Personel dosyası (son)");

  // 3. Reviewed again: published with the current tags and a new key (a definitive 412 ended the earlier operation).
  await action(page, "publish").click();
  await expect(actionDialog(page)).toContainText("Personel dosyası (son)");
  await actionDialog(page).locator('[data-action-confirm="publish"]').click();
  await expectNotice(page, "success", t.actions.published);
  expect(sent).toHaveLength(2);
  expect(sent[1]!.key).not.toBe(sent[0]!.key);
  expect(sent[1]!.templateIfMatch).not.toBe(sent[0]!.templateIfMatch);
  expect((await storedTemplate(page, workspaceId, templateId)).body.status).toBe("published");
  await other.context.close();
});

test("TJ13 [en] a lost publish answer: 'Try again' resends the identical request and the API replays it; one version is published", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Retry Ltd");
  const { t } = copyOf("en");
  const templateId = await seedTemplate(page, workspaceId, "Retry pack", ["Passport copy"]);
  const sent = recordActions(page);
  await openTemplate(page, "en", workspaceId, templateId);
  const cut = await cutNextAnswer(page, /\/draft\/publish$/, "POST");

  await action(page, "publish").click();
  await actionDialog(page).locator('[data-action-confirm="publish"]').click();
  await expect(actionDialog(page)).toContainText(t.actions.ambiguousPublish);
  await expect(actionDialog(page).locator('[data-action-confirm="publish"]')).toHaveText(t.actions.retry);
  expect(cut()).toBe(true);
  await shot(page, testInfo, "en-publish-ambiguous");
  // The API did the work; the UI did not claim it.
  expect((await storedTemplate(page, workspaceId, templateId)).body.status).toBe("published");

  await actionDialog(page).locator('[data-action-confirm="publish"]').click();
  await expectNotice(page, "success", t.actions.published);
  expect(sent).toHaveLength(2);
  expect(sent[1]).toEqual(sent[0]);
  const versions = (await gateway(page, "GET", `${templatesPath(workspaceId)}/${templateId}/versions`)).body!.items as { published: boolean }[];
  expect(versions.filter((v) => v.published)).toHaveLength(1);
});

test("TJ14 [tr] archive from the library: confirmed, irreversible, read-only afterwards; its published version stays readable; a copy is independent", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Arşiv Ltd");
  const { t } = copyOf("tr");
  const base = templatesPath(workspaceId);
  const templateId = await seedTemplate(page, workspaceId, "Eski sözleşme seti", ["Vergi levhası"]);
  const versionId = (await storedDraft(page, workspaceId, templateId)).body.id;
  expect((await publishDirect(page, workspaceId, templateId, { draft: (await storedDraft(page, workspaceId, templateId)).etag, template: (await storedTemplate(page, workspaceId, templateId)).etag })).status).toBe(200);
  const sent = recordActions(page);

  await page.goto(`/tr/w/${workspaceId}/templates`);
  await libraryCard(page, "Eski sözleşme seti").locator('[data-template-action="archive"]').click();
  await expect(actionDialog(page)).toContainText("Eski sözleşme seti");
  await shot(page, testInfo, "tr-archive-confirm");
  await actionDialog(page).locator('[data-action-confirm="archive"]').click();
  await expect(page.locator("[data-library-notice]")).toContainText(t.actions.archived);
  await expect(libraryCard(page, "Eski sözleşme seti")).toHaveCount(0);
  const reviewedTag = sent[0]!.ifMatch;
  expect(sent).toEqual([{ path: `${base}/${templateId}/archive`, ifMatch: reviewedTag, templateIfMatch: undefined, key: expect.any(String) }]);

  await page.locator('[data-view="archived"]').click();
  const archivedCard = libraryCard(page, "Eski sözleşme seti");
  await expect(archivedCard.locator('[data-template-edit="view"]')).toBeVisible();
  await expect(archivedCard.locator('[data-template-action="duplicate"]')).toBeVisible();
  await expect(archivedCard.locator('[data-template-action="archive"], [data-template-edit="edit"]')).toHaveCount(0);
  await shot(page, testInfo, "tr-library-archived");

  // Irreversible and read-only: every write is 409; the published version is still readable and unchanged.
  const archived = await storedTemplate(page, workspaceId, templateId);
  expect(archived.body.status).toBe("archived");
  const writes = [
    await gateway(page, "PATCH", `${base}/${templateId}`, { body: { name: "Yeni" }, ifMatch: archived.etag }),
    await gateway(page, "POST", `${base}/${templateId}/draft`, { key: `t03t02-${templateId}-d`, ifMatch: archived.etag }),
    await gateway(page, "POST", `${base}/${templateId}/archive`, { key: `t03t02-${templateId}-a`, ifMatch: archived.etag }),
  ];
  expect(writes.map((w) => w.status)).toEqual([409, 409, 409]);
  const version = await gateway(page, "GET", `${base}/${templateId}/versions/${versionId}`);
  expect(version.status).toBe(200);
  expect(version.body!.published).toBe(true);

  await archivedCard.locator('[data-template-edit="view"]').click();
  await expect(page.locator("[data-template-builder]")).toContainText(t.builder.archivedTitle);
  await expect(page.locator("[data-template-name-input], [data-save], [data-template-action='publish'], [data-template-action='archive']")).toHaveCount(0);
  await shot(page, testInfo, "tr-builder-archived");

  // Duplicate an archived template: a new, independent draft; the source stays archived.
  await action(page, "duplicate").click();
  await actionDialog(page).locator('[data-action-confirm="duplicate"]').click();
  await page.waitForURL(/\/templates\/[0-9a-f-]{36}\/edit\?copied=1$/);
  const copyId = new URL(page.url()).pathname.split("/").at(-2)!;
  expect(copyId).not.toBe(templateId);
  await expectNotice(page, "info", t.actions.duplicatedNotice);
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Eski sözleşme seti");
  await expect.poll(() => cardLabels(page)).toEqual(["Vergi levhası"]);
  await shot(page, testInfo, "tr-builder-copied");
  expect((await storedTemplate(page, workspaceId, copyId)).body.status).toBe("draft");
  expect((await storedTemplate(page, workspaceId, templateId)).etag).toBe(archived.etag);
});

test("TJ15 [en] duplicate uses the published snapshot name; a card that changed meanwhile is re-reviewed; the actions fit a phone", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo);
  const { address, workspaceId } = await ownerWithWorkspace(page, "en", "Snapshot Co");
  const { t } = copyOf("en");
  const base = templatesPath(workspaceId);
  const templateId = await seedTemplate(page, workspaceId, "Vendor pack A", ["W-9 form", "Insurance"]);
  expect((await publishDirect(page, workspaceId, templateId, { draft: (await storedDraft(page, workspaceId, templateId)).etag, template: (await storedTemplate(page, workspaceId, templateId)).etag })).status).toBe(200);
  // Renamed without an open draft (allowed by T02 §6.7): the published version keeps its snapshot name "A".
  expect((await gateway(page, "PATCH", `${base}/${templateId}`, { body: { name: "Vendor pack B" }, ifMatch: (await storedTemplate(page, workspaceId, templateId)).etag })).status).toBe(200);
  const sent = recordActions(page);

  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`/en/w/${workspaceId}/templates`);
  await expect(libraryCard(page, "Vendor pack B")).toBeVisible();
  expect(await noOverflow(page)).toBe(true);
  await shot(page, testInfo, "en-library-actions-390");

  // The card was reviewed as shown; another session changes the template before the click: nothing is sent, the list refreshes.
  const other = await secondSession(browser, testInfo, address, "en");
  expect((await gateway(other.page, "PATCH", `${base}/${templateId}`, { body: { name: "Vendor pack C" }, ifMatch: (await storedTemplate(other.page, workspaceId, templateId)).etag })).status).toBe(200);
  await libraryCard(page, "Vendor pack B").locator('[data-template-action="duplicate"]').click();
  await expect(page.locator('[data-library-notice="warning"]')).toContainText(t.actions.changed);
  await expect(actionDialog(page)).toHaveCount(0);
  await expect(libraryCard(page, "Vendor pack C")).toBeVisible();
  await expect(libraryCard(page, "Vendor pack B")).toHaveCount(0);
  expect(sent).toEqual([]);
  await other.context.close();

  await libraryCard(page, "Vendor pack C").locator('[data-template-action="duplicate"]').click();
  await expect(actionDialog(page)).toContainText(t.actions.duplicateBody);
  expect(await noOverflow(page)).toBe(true);
  await shot(page, testInfo, "en-duplicate-confirm-390");
  const source = await storedTemplate(page, workspaceId, templateId);
  await actionDialog(page).locator('[data-action-confirm="duplicate"]').click();
  await page.waitForURL(/\/templates\/[0-9a-f-]{36}\/edit\?copied=1$/);
  const copyId = new URL(page.url()).pathname.split("/").at(-2)!;
  await expectNotice(page, "info", t.actions.duplicatedNotice);
  await expect(page.locator("[data-template-name-input]")).toHaveValue("Vendor pack A");
  await expect.poll(() => cardLabels(page)).toEqual(["W-9 form", "Insurance"]);
  expect(sent).toEqual([{ path: `${base}/${templateId}/duplicate`, ifMatch: undefined, templateIfMatch: undefined, key: expect.any(String) }]);
  // The source is untouched: still published, still "C", same tag.
  expect(await storedTemplate(page, workspaceId, templateId)).toEqual(source);
  expect((await storedTemplate(page, workspaceId, copyId)).body.status).toBe("draft");
});

test("TJ16 [en] authorization: a Viewer gets no actions and is refused (403); another tenant gets 404; nothing changes", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Guarded Ltd");
  const base = templatesPath(workspaceId);
  const templateId = await seedTemplate(page, workspaceId, "Guarded pack", ["Passport copy"]);
  const viewer = await colleague(browser, testInfo, workspaceId, "viewer", "en");
  await viewer.page.goto(`/en/w/${workspaceId}/templates`);
  await expect(libraryCard(viewer.page, "Guarded pack")).toBeVisible();
  await expect(viewer.page.locator("[data-template-action]")).toHaveCount(0);

  const template = await storedTemplate(page, workspaceId, templateId);
  const draft = await storedDraft(page, workspaceId, templateId);
  // Status and the API's problem code: the decision is the server's (not a CSRF or gateway refusal; security review L-1).
  const attempt = async (as: Page, workspace: string) =>
    [
      await publishDirect(as, workspace, templateId, { draft: draft.etag, template: template.etag }),
      await gateway(as, "POST", `${templatesPath(workspace)}/${templateId}/archive`, { key: `t03t02-${randomUUID()}`, ifMatch: template.etag }),
      await gateway(as, "POST", `${templatesPath(workspace)}/${templateId}/duplicate`, { key: `t03t02-${randomUUID()}` }),
    ].map((r) => `${r.status} ${String(r.body?.code)}`);
  expect(await attempt(viewer.page, workspaceId)).toEqual(["403 FORBIDDEN", "403 FORBIDDEN", "403 FORBIDDEN"]);

  const strangerContext = await browser.newContext();
  await asClient(strangerContext, testInfo, "stranger");
  const stranger = await strangerContext.newPage();
  const elsewhere = await ownerWithWorkspace(stranger, "en", "Elsewhere Inc");
  expect(await attempt(stranger, workspaceId)).toEqual(["404 NOT_FOUND", "404 NOT_FOUND", "404 NOT_FOUND"]);
  expect(await attempt(stranger, elsewhere.workspaceId)).toEqual(["404 NOT_FOUND", "404 NOT_FOUND", "404 NOT_FOUND"]);

  expect((await storedTemplate(page, workspaceId, templateId)).etag).toBe(template.etag);
  expect((await storedDraft(page, workspaceId, templateId)).etag).toBe(draft.etag);
  expect(((await gateway(page, "GET", base)).body!.items as unknown[]).length).toBe(1);
  expect(((await gateway(stranger, "GET", templatesPath(elsewhere.workspaceId))).body!.items as unknown[]).length).toBe(0);
  await Promise.all([viewer.context.close(), strangerContext.close()]);
});
