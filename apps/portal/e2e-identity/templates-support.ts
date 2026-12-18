// Shared helpers of the real-stack Templates journeys (T02-T03 templates.spec.ts). Synthetic data only; the same stack and
// account helpers as the Contacts journeys (contacts-support.ts).
import { randomUUID } from "node:crypto";

import { expect, type Locator, type Page } from "@playwright/test";

import { FIELD_CONFIG_EDITOR_MESSAGES } from "../../../packages/ui/src/components/forms/FieldConfigEditor.messages.ts";
import { REQUIREMENT_LIST_EDITOR_MESSAGES } from "../../../packages/ui/src/components/forms/RequirementListEditor.messages.ts";
import { templates } from "../lib/i18n/messages/templates.ts";
import { gateway, select, type Locale } from "./contacts-support.ts";

export const copyOf = (locale: Locale) => ({ t: templates[locale], list: REQUIREMENT_LIST_EDITOR_MESSAGES[locale], field: FIELD_CONFIG_EDITOR_MESSAGES[locale] });

export type ApiField = { fieldKey: string; position: number; type: string; label: string; isRequired: boolean };
export type ApiVersion = { id: string; fields: ApiField[]; description?: string | null };
export type ApiTemplate = { id: string; name: string; status: string };

export const templatesPath = (workspaceId: string) => `/api/v1/workspaces/${workspaceId}/templates`;

/** The builder's address for a new template, reached through the library like a user. */
export async function openNewTemplate(page: Page, locale: Locale, workspaceId: string) {
  await page.goto(`/${locale}/w/${workspaceId}/templates`);
  await page.locator("[data-new-template]").click();
  await page.waitForURL(new RegExp(`/${locale}/w/${workspaceId}/templates/new$`));
  await expect(page.locator("[data-template-name-input]")).toBeVisible();
}

export async function openTemplate(page: Page, locale: Locale, workspaceId: string, templateId: string) {
  await page.goto(`/${locale}/w/${workspaceId}/templates/${templateId}/edit`);
  await expect(page.locator("[data-template-name-input]")).toBeVisible();
}

export async function addRequirement(page: Page, locale: Locale, label: string, type: keyof (typeof FIELD_CONFIG_EDITOR_MESSAGES)["en"]["types"] = "short_text") {
  const { list, field } = copyOf(locale);
  await page.locator("[data-requirement-add]").click();
  const form = page.locator("[data-requirement-add-form]");
  await form.getByRole("textbox", { name: list.addName }).fill(label);
  if (type !== "short_text") await select(page, list.addType, field.types[type]);
  await form.locator("[data-requirement-add-submit]").click();
  await expect(page.locator("[data-requirement-announcement]")).toHaveText(list.announceAdded(label));
}

/** The requirement cards' visible labels, in order. */
export const cardLabels = (page: Page) => page.locator("[data-requirement] [data-control=select] bdi").allInnerTexts();

const exactly = (text: string) => new RegExp(`^${text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}$`);

export const card = (page: Page, label: string): Locator => page.locator("[data-requirement]").filter({ has: page.locator("[data-control=select] bdi", { hasText: exactly(label) }) });

export async function save(page: Page) {
  await page.locator("[data-save]").click();
}

export async function expectNotice(page: Page, tone: "success" | "info" | "warning" | "error", text: string) {
  const notice = page.locator("[data-notice]");
  await expect(notice).toHaveAttribute("data-notice", tone);
  await expect(notice).toContainText(text);
}

/** The template id from the builder's address after a create (history.replaceState to …/{id}/edit). */
export async function createdId(page: Page): Promise<string> {
  await page.waitForURL(/\/templates\/[0-9a-f-]{36}\/edit$/);
  return new URL(page.url()).pathname.split("/").at(-2)!;
}

/** The stored draft, read through the gateway from the page (the test's own request, marked X-E2E-Direct). */
export async function storedDraft(page: Page, workspaceId: string, templateId: string) {
  const response = await gateway(page, "GET", `${templatesPath(workspaceId)}/${templateId}/draft`);
  expect(response.status).toBe(200);
  return { etag: response.etag!, body: response.body as unknown as ApiVersion };
}

export async function storedTemplate(page: Page, workspaceId: string, templateId: string) {
  const response = await gateway(page, "GET", `${templatesPath(workspaceId)}/${templateId}`);
  expect(response.status).toBe(200);
  return { etag: response.etag!, body: response.body as unknown as ApiTemplate };
}

/** A template created directly (not through the builder), for journeys that start from an existing draft. */
export async function seedTemplate(page: Page, workspaceId: string, name: string, labels: string[], isRequired = true, description?: string) {
  const fields = labels.map((label, position) => ({ fieldKey: `f_${randomUUID().replaceAll("-", "").slice(0, 12)}`, position, type: "short_text", label, isRequired, config: { schemaVersion: 1, minLength: 1, maxLength: 120 } }));
  const body = description === undefined ? { name, fields } : { name, description, fields };
  const response = await gateway(page, "POST", templatesPath(workspaceId), { body, key: `t02t03-${randomUUID()}` });
  expect(response.status, "the seed template is created").toBe(201);
  return (response.body as unknown as ApiTemplate).id;
}

/** A gateway request with a chosen media type and raw body (R-1: bodies the UI never produces). */
export async function rawGateway(page: Page, method: string, path: string, init: { body: string; contentType: string; ifMatch?: string }) {
  return page.evaluate(
    async ({ method, path, init }) => {
      const holder = window as unknown as { __c01t02Csrf?: string };
      holder.__c01t02Csrf ??= ((await (await fetch("/api/v1/auth/csrf", { credentials: "same-origin" })).json()) as { token: string }).token;
      const headers: Record<string, string> = { "X-CSRF-Token": holder.__c01t02Csrf, Accept: "application/json", "Content-Type": init.contentType, "X-E2E-Direct": "1" };
      if (init.ifMatch) headers["If-Match"] = init.ifMatch;
      const response = await fetch(path, { method, headers, credentials: "same-origin", body: init.body });
      const text = await response.text();
      return { status: response.status, cacheControl: response.headers.get("cache-control"), body: text ? (JSON.parse(text) as Record<string, unknown>) : null };
    },
    { method, path, init },
  );
}

/** Serves the real API's answer to the first matching request cut in half (an incomplete body; the API did the work). */
export async function cutNextAnswer(page: Page, pattern: RegExp, method: string) {
  let cut = false;
  await page.route(pattern, async (route) => {
    if (cut || route.request().method() !== method || route.request().headers()["x-e2e-direct"]) return route.fallback();
    cut = true;
    const response = await route.fetch();
    const text = await response.text();
    await route.fulfill({ response, body: text.slice(0, Math.floor(text.length / 2)) });
  });
  return () => cut;
}

/** T03-T02: publish through the gateway from the page (the test's own request), with both preconditions (ADR-022). */
export async function publishDirect(page: Page, workspaceId: string, templateId: string, tags: { draft: string; template: string }, key = `t03t02-${randomUUID()}`) {
  return page.evaluate(
    async ({ path, tags, key }) => {
      const holder = window as unknown as { __c01t02Csrf?: string };
      holder.__c01t02Csrf ??= ((await (await fetch("/api/v1/auth/csrf", { credentials: "same-origin" })).json()) as { token: string }).token;
      const headers = { "X-CSRF-Token": holder.__c01t02Csrf, Accept: "application/json", "X-E2E-Direct": "1", "Idempotency-Key": key, "If-Match": tags.draft, "X-Template-If-Match": tags.template };
      const response = await fetch(path, { method: "POST", headers, credentials: "same-origin" });
      const text = await response.text();
      return { status: response.status, etag: response.headers.get("etag"), body: text ? (JSON.parse(text) as Record<string, unknown>) : null };
    },
    { path: `${templatesPath(workspaceId)}/${templateId}/draft/publish`, tags, key },
  );
}

/** The confirmation dialog of a template action (T03-T02 TemplateActionDialog). */
export const actionDialog = (page: Page) => page.getByRole("dialog");

/** Records the UI's own template action requests (not the test's X-E2E-Direct ones): method, path and the headers that matter. */
export function recordActions(page: Page) {
  const seen: { path: string; ifMatch: string | undefined; templateIfMatch: string | undefined; key: string | undefined }[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (request.method() !== "POST" || !/\/(draft\/publish|archive|duplicate)$/.test(path) || request.headers()["x-e2e-direct"]) return;
    const headers = request.headers();
    seen.push({ path, ifMatch: headers["if-match"], templateIfMatch: headers["x-template-if-match"], key: headers["idempotency-key"] });
  });
  return seen;
}
