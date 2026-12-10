// Shared helpers for the portal browser tests. Same checks and thresholds as packages/ui/visual
// (UI_Design_System.md §03/§07): axe on the whole document, no horizontal overflow, >= 44 px mobile
// targets, 200 % text reflow and reduced motion. Synthetic ids and tokens only.
import { createRequire } from "node:module";

import { expect, type Page } from "@playwright/test";

const require = createRequire(import.meta.url);
const AXE = require.resolve("axe-core/axe.min.js");

export const WS = "0f8fad5b-d9cb-469f-a165-70867728950e";
export const TOKEN = "kX9-synthetic-opaque-token-7Qm2";
export const LOCALES = ["tr", "en"] as const;
export const THEMES = ["light", "dark"] as const;
export const WIDTHS = [320, 390, 768, 1440] as const;
export type PortalLocale = (typeof LOCALES)[number];

/**
 * A synthetic business session cookie. These tests configure no API origin, so the portal cannot verify it and a
 * business route fails closed as "unavailable" (the state with a cookie the API cannot check). Without any cookie a
 * business route redirects to sign-in (I02-T03; e2e/signin.spec.ts).
 */
export async function presentBusinessCookie(page: Page) {
  // Chromium treats 127.0.0.1 as a secure context, so it stores and sends a Secure (__Host-) cookie over plain HTTP.
  await page.context().addCookies([{ name: "__Host-dr-business", value: "synthetic-unverifiable-session", domain: "127.0.0.1", path: "/", secure: true, httpOnly: true, sameSite: "Lax" }]);
}

/**
 * Every distinct page state the portal can render without an API. W01's selection and onboarding pages need a verified
 * session, so here (no API origin) they render the "unavailable" access state; their working states are covered by the
 * real full-stack journeys (e2e-identity/workspaces.spec.ts).
 */
export const PAGES = [
  { name: "entry", path: (l: PortalLocale) => `/${l}`, status: 200, localized: true },
  { name: "business denied", path: (l: PortalLocale) => `/${l}/w/${WS}`, status: 200, localized: true, businessCookie: true },
  { name: "recipient session denied", path: (l: PortalLocale) => `/${l}/r/request`, status: 200, localized: true },
  { name: "recipient token landing", path: (l: PortalLocale) => `/${l}/r/${TOKEN}`, status: 200, localized: true },
  { name: "ops denied", path: (l: PortalLocale) => `/${l}/ops`, status: 200, localized: true },
  { name: "locale not-found", path: (l: PortalLocale) => `/${l}/w/not-a-uuid`, status: 404, localized: true },
  { name: "unsupported locale (bilingual 404)", path: () => `/de/w/${WS}`, status: 404, localized: false },
  { name: "runtime error boundary", path: (l: PortalLocale) => `/${l}/e2e-fixtures/error`, status: 500, localized: true },
  // I01-T02: registration and account completion (synthetic document configuration; see playwright.config.ts).
  { name: "sign-up", path: (l: PortalLocale) => `/${l}/signup`, status: 200, localized: true },
  { name: "verification without a link", path: (l: PortalLocale) => `/${l}/verify-email`, status: 200, localized: true },
  { name: "account completion", path: (l: PortalLocale) => `/${l}/verify-email#token=${TOKEN}`, status: 200, localized: true },
  // I02: sign-in, plain and with each notice.
  { name: "sign-in", path: (l: PortalLocale) => `/${l}/login`, status: 200, localized: true },
  { name: "sign-in after expiry", path: (l: PortalLocale) => `/${l}/login?reason=expired&returnTo=%2F${l}%2Fw%2F${WS}`, status: 200, localized: true },
  { name: "sign-in after sign-out", path: (l: PortalLocale) => `/${l}/login?reason=signedOut`, status: 200, localized: true },
  { name: "workspace selection unavailable", path: (l: PortalLocale) => `/${l}/workspaces`, status: 200, localized: true, businessCookie: true },
  { name: "onboarding unavailable", path: (l: PortalLocale) => `/${l}/onboarding`, status: 200, localized: true, businessCookie: true },
] as const;

/** Opens a page at a viewport, theme and (if the page is localized) locale; waits for hydration. */
export async function open(
  page: Page,
  path: string,
  { width = 1440, theme = "light", businessCookie = false }: { width?: number; theme?: "light" | "dark"; businessCookie?: boolean } = {},
) {
  if (businessCookie) await presentBusinessCookie(page);
  await page.setViewportSize({ width, height: width < 768 ? 844 : 900 });
  const res = await page.goto(path);
  await page.getByRole("heading", { level: 1 }).first().waitFor();
  await waitForHydration(page);
  // Theme selection is an open decision (UI_Design_System §Open decisions); the tokens switch on
  // <html data-theme>, exactly as the Storybook toolbar sets it.
  await page.evaluate((t) => document.documentElement.setAttribute("data-theme", t), theme);
  // Controls have colour transitions; measure contrast only after the theme change has settled.
  await page.waitForFunction(() => document.getAnimations().every((a) => a.playState !== "running"));
  return res;
}

/**
 * Waits until React has hydrated the page's interactive controls (event handlers attached), so a key
 * press is not lost on server-rendered markup. Pages without client controls resolve immediately.
 */
export async function waitForHydration(page: Page) {
  await page.waitForFunction(() =>
    [...document.querySelectorAll("button")].every((el) => Object.keys(el).some((k) => k.startsWith("__reactProps"))),
  );
}

export async function runAxe(page: Page, tags = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"]) {
  if (!(await page.evaluate(() => "axe" in window))) await page.addScriptTag({ path: AXE });
  return page.evaluate(async (t) => {
    // @ts-expect-error injected above
    const result = await window.axe.run(document, { runOnly: { type: "tag", values: t } });
    return result.violations.map((v: { id: string; nodes: { target: string[] }[] }) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`);
  }, tags);
}

export const horizontalOverflow = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);

/**
 * Interactive targets under 44x44 (inline links in running text are exempt, WCAG 2.5.8). A checkbox is measured
 * by its label row, which is its hit area (the shared Checkbox toggles on the whole row); Radix's hidden native
 * input is not a target.
 */
export function smallTargets(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const small: string[] = [];
    for (const el of document.querySelectorAll<HTMLElement>("button, a[href], input, select, textarea")) {
      if (el.closest("[aria-hidden=true]") || el.closest("[data-link-variant=inline]")) continue;
      if (el instanceof HTMLInputElement && el.type === "checkbox" && el.getAttribute("aria-hidden") === "true") continue;
      const target = el.getAttribute("role") === "checkbox" ? (el.parentElement ?? el) : el;
      const r = target.getBoundingClientRect();
      if (r.width <= 1 || r.height <= 1) continue; // visually hidden skip link (not focused)
      if (r.width < 43.5 || r.height < 43.5) small.push(`${el.tagName.toLowerCase()} "${el.textContent?.trim().slice(0, 30)}" ${Math.round(r.width)}x${Math.round(r.height)}`);
    }
    return small;
  });
}

export async function setTextScale(page: Page, percent: number) {
  await page.evaluate((p) => {
    document.documentElement.style.fontSize = `${p}%`;
  }, percent);
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
}

export function clippedText(page: Page): Promise<string[]> {
  return page.evaluate(() =>
    [...document.querySelectorAll<HTMLElement>("body *")]
      .filter((el) => {
        const s = getComputedStyle(el);
        const clips = s.overflowX === "hidden" || s.overflowX === "clip" || s.textOverflow === "ellipsis";
        const hidden = el.getBoundingClientRect().width <= 1 || el.closest(".sr-only:not([data-force-visible])");
        return clips && !hidden && el.textContent?.trim() && el.scrollWidth > el.clientWidth + 1;
      })
      .map((el) => `${el.tagName.toLowerCase()} "${el.textContent!.trim().slice(0, 30)}"`),
  );
}

/** Heading levels in document order; asserts one h1 and no skipped level. */
export async function expectHeadingOutline(page: Page) {
  const levels = await page.evaluate(() => [...document.querySelectorAll("h1, h2, h3, h4, h5, h6")].filter((h) => (h as HTMLElement).offsetParent !== null).map((h) => Number(h.tagName[1])));
  expect(levels.filter((l) => l === 1), `exactly one h1 in ${JSON.stringify(levels)}`).toHaveLength(1);
  expect(levels[0], "the outline starts at h1").toBe(1);
  for (let i = 1; i < levels.length; i++) expect(levels[i]! - levels[i - 1]!, `no skipped heading level in ${JSON.stringify(levels)}`).toBeLessThanOrEqual(1);
}
