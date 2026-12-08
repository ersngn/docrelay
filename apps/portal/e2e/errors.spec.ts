// F05-T03 error boundaries, not-found and authorization states in both languages. The runtime error comes
// from the e2e-only fixture route (DOCRELAY_PORTAL_E2E_FIXTURES=1 builds), which throws a synthetic
// error whose message imitates a token and a workspace id.
import { expect, test } from "@playwright/test";

import { open, TOKEN, WS } from "./support";

const ERROR = {
  tr: { title: "Bu sayfa yüklenemedi", retry: "Tekrar dene", reload: "Sayfayı yeniden yükle", doc: "Hata · DocRelay" },
  en: { title: "This page couldn't be loaded", retry: "Try again", reload: "Reload page", doc: "Error · DocRelay" },
} as const;

for (const locale of ["tr", "en"] as const) {
  const copy = ERROR[locale];

  test.describe(`runtime error boundary (${locale})`, () => {
    test("localized alert, focus on the heading, nothing from the thrown error", async ({ page }) => {
      const consoleLines: string[] = [];
      page.on("console", (m) => consoleLines.push(m.text()));
      const res = await open(page, `/${locale}/e2e-fixtures/error`);
      expect(res?.status()).toBe(500);
      await expect(page.locator("html")).toHaveAttribute("lang", locale);
      await expect(page).toHaveTitle(copy.doc);
      const alert = page.getByRole("alert");
      await expect(alert.getByRole("heading", { level: 1 })).toHaveText(copy.title);
      await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
      const text = await page.locator("body").innerText();
      for (const secret of ["synthetic-failure", TOKEN, WS, "digest", "Error:", "at "]) expect(text).not.toContain(secret);
      // The application itself logs nothing about the error (no URLs, no messages).
      expect(consoleLines.filter((l) => l.includes(TOKEN) || l.includes(WS) || l.includes("e2e-fixtures"))).toEqual([]);
    });

    test("Try again re-requests the segment; a persistent failure stays an error, not a false success", async ({ page }) => {
      await open(page, `/${locale}/e2e-fixtures/error`);
      const rscRequests: string[] = [];
      page.on("request", (r) => {
        if (r.headers()["rsc"] === "1") rscRequests.push(r.url());
      });
      await page.getByRole("button", { name: copy.retry }).click();
      await expect.poll(() => rscRequests.length, { message: "retry() re-fetches from the server" }).toBeGreaterThan(0);
      await expect(page.getByRole("alert").getByRole("heading", { level: 1 })).toHaveText(copy.title);
      await expect(page.getByRole("button", { name: copy.reload })).toBeVisible();
    });

    test("Reload page performs a full reload (second recovery path)", async ({ page }) => {
      await open(page, `/${locale}/e2e-fixtures/error`);
      const reload = page.waitForEvent("load");
      await page.getByRole("button", { name: copy.reload }).click();
      await reload;
      await expect(page.getByRole("heading", { level: 1 })).toHaveText(copy.title);
    });

    test("keyboard: recovery actions follow the heading in tab order with a visible focus ring", async ({ page }) => {
      await open(page, `/${locale}/e2e-fixtures/error`);
      await page.keyboard.press("Tab");
      // Focus starts on the heading, so the next stops are the recovery actions, then nothing hidden.
      const order: string[] = [];
      for (let i = 0; i < 2; i++) {
        order.push(await page.evaluate(() => document.activeElement?.textContent?.trim() ?? ""));
        const outline = await page.evaluate(() => {
          const s = getComputedStyle(document.activeElement!);
          return { style: s.outlineStyle, width: parseFloat(s.outlineWidth) };
        });
        expect(outline.style).not.toBe("none");
        expect(outline.width).toBeGreaterThanOrEqual(2);
        await page.keyboard.press("Tab");
      }
      expect(order).toEqual([copy.retry, copy.reload]);
    });
  });
}

test.describe("not-found and authorization states in both languages", () => {
  const NOT_FOUND = { tr: "Bu sayfa bulunamadı", en: "This page can't be found" };
  for (const locale of ["tr", "en"] as const) {
    test(`${locale}: unknown or malformed workspace ids are a localized, non-retryable 404`, async ({ page }) => {
      const res = await open(page, `/${locale}/w/not-a-uuid`);
      expect(res?.status()).toBe(404);
      await expect(page.locator("html")).toHaveAttribute("lang", locale);
      await expect(page.getByRole("heading", { level: 1 })).toHaveText(NOT_FOUND[locale]);
      await expect(page.locator("[data-error-boundary]")).toHaveCount(0);
      await expect(page.getByRole("button", { name: /Try again|Tekrar dene/ })).toHaveCount(0);
      await expect(page.getByRole("link", { name: locale === "tr" ? "Portal ana sayfasına git" : "Go to the portal home" })).toHaveAttribute("href", `/${locale}`);
      expect(await page.locator("body").innerText()).not.toContain("not-a-uuid");
    });
  }

  const DENIED = {
    tr: { business: "Erişim şu anda doğrulanamıyor", recipient: "Erişim şu anda doğrulanamıyor", ops: "Erişim şu anda doğrulanamıyor" },
    en: { business: "Access can't be verified right now", recipient: "Access can't be verified right now", ops: "Access can't be verified right now" },
  };
  for (const locale of ["tr", "en"] as const) {
    test(`${locale}: denied states are expected outcomes, not runtime errors`, async ({ page }) => {
      for (const [surface, path] of [["business", `/${locale}/w/${WS}`], ["recipient", `/${locale}/r/request`], ["ops", `/${locale}/ops`]] as const) {
        const res = await open(page, path, { businessCookie: surface === "business" });
        expect(res?.status(), path).toBe(200);
        await expect(page.getByRole("heading", { level: 1 })).toHaveText(DENIED[locale][surface]);
        await expect(page.locator("[data-access-state=unavailable]")).toBeVisible();
        await expect(page.locator("[data-error-boundary]"), path).toHaveCount(0);
        await expect(page.getByRole("navigation"), path).toHaveCount(0);
      }
    });
  }
});
