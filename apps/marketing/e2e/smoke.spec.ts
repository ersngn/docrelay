import { createRequire } from "node:module";

import { expect, test, type Page } from "@playwright/test";

import { ALL_PAGES, WIDTHS } from "./pages";

const require = createRequire(import.meta.url);
const AXE = require.resolve("axe-core/axe.min.js");

test.describe("navigation and locale", () => {
  test("desktop navigation marks the current page", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/en");
    const nav = page.getByRole("navigation", { name: "Main" }).first();
    await nav.getByRole("link", { name: "Features" }).click();
    await expect(page).toHaveURL(/\/en\/features$/);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Everything a document request needs. Nothing it doesn't.");
    await expect(nav.getByRole("link", { name: "Features" })).toHaveAttribute("aria-current", "page");
  });

  test("language switch keeps the same page and updates lang", async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/en/security");
    await page.getByRole("link", { name: "Bu sayfayı Türkçe görüntüle" }).click();
    await expect(page).toHaveURL(/\/tr\/guvenlik$/);
    await expect(page.locator("html")).toHaveAttribute("lang", "tr");
    await expect(page.getByRole("heading", { level: 1 })).toContainText("e-postayla göndermek istemediği");
    await page.getByRole("link", { name: "View this page in English" }).click();
    await expect(page).toHaveURL(/\/en\/security$/);
    await expect(page.locator("html")).toHaveAttribute("lang", "en");
  });

  test("root language chooser leads to each locale", async ({ page }) => {
    await page.goto("/");
    await page.getByRole("link", { name: /Türkçe/ }).click();
    await expect(page).toHaveURL(/\/tr$/);
    await expect(page.getByRole("heading", { level: 1 })).toContainText("Evrak peşinde koşmayı bırakın.");
  });

  test("wrong-locale and unknown slugs are 404 and noindex", async ({ page }) => {
    for (const path of ["/en/ozellikler", "/tr/features", "/en/pricing", "/de", "/xx/yy"]) {
      const res = await page.goto(path);
      expect(res?.status(), path).toBe(404);
      expect(res?.headers()["x-robots-tag"], path).toBe("noindex, nofollow");
      await expect(page.locator('meta[name="robots"]').first(), path).toHaveAttribute("content", /noindex/);
      await expect(page.locator("html"), path).toHaveAttribute("lang", /^(en|tr)$/);
      await expect(page.getByRole("heading", { level: 1 }), path).toBeVisible();
    }
    await page.goto("/de");
    await expect(page.getByText("Sayfa bulunamadı")).toBeVisible();
    await expect(page.getByText("Page not found")).toBeVisible();
  });

  test("mobile menu closes when focus moves past it", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto("/en");
    await page.getByRole("button", { name: "Open menu" }).click();
    const cta = page.getByRole("navigation", { name: "Main" }).last().getByRole("link", { name: "Preview the early-access form" });
    await cta.focus();
    await page.keyboard.press("Tab");
    await expect(page.getByRole("button", { name: "Open menu" })).toHaveAttribute("aria-expanded", "false");
  });

  test("every response carries noindex and the CSP", async ({ request }) => {
    for (const path of ["/", ...ALL_PAGES, "/robots.txt", "/sitemap.xml"]) {
      const res = await request.get(path);
      expect(res.status(), path).toBe(200);
      expect(res.headers()["x-robots-tag"], path).toBe("noindex, nofollow");
      expect(res.headers()["content-security-policy"], path).toContain("form-action 'none'");
    }
  });
});

test.describe("keyboard and mobile menu", () => {
  test("skip link is the first tab stop and moves focus to main", async ({ page }) => {
    await page.goto("/en/features");
    await page.keyboard.press("Tab");
    const skip = page.getByRole("link", { name: "Skip to main content" });
    await expect(skip).toBeFocused();
    await expect(skip).toBeVisible();
    await page.keyboard.press("Enter");
    await expect(page.locator("main#main")).toBeFocused();
  });

  test("mobile menu opens, closes with Escape and restores focus", async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto("/tr");
    const button = page.getByRole("button", { name: "Menüyü aç" });
    await expect(button).toHaveAttribute("aria-expanded", "false");
    const menu = page.getByRole("navigation", { name: "Ana menü" }).last();
    await expect(menu.getByRole("link", { name: "Güvenlik" })).toBeHidden();

    await button.focus();
    await page.keyboard.press("Enter");
    const close = page.getByRole("button", { name: "Menüyü kapat" });
    await expect(close).toHaveAttribute("aria-expanded", "true");
    await expect(menu.getByRole("link", { name: "Güvenlik" })).toBeVisible();

    await page.keyboard.press("Escape");
    await expect(page.getByRole("button", { name: "Menüyü aç" })).toBeFocused();
    await expect(menu.getByRole("link", { name: "Güvenlik" })).toBeHidden();

    await page.getByRole("button", { name: "Menüyü aç" }).click();
    await menu.getByRole("link", { name: "Güvenlik" }).click();
    await expect(page).toHaveURL(/\/tr\/guvenlik$/);
  });

  test("FAQ items are keyboard operable", async ({ page }) => {
    await page.goto("/en");
    const summary = page.locator("summary", { hasText: "Can I use DocRelay today?" });
    await summary.focus();
    await page.keyboard.press("Enter");
    await expect(page.getByText("Not yet. DocRelay is in development")).toBeVisible();
  });
});

test.describe("mock early-access form", () => {
  async function trackRequests(page: Page) {
    const requests: string[] = [];
    page.on("request", (r) => requests.push(`${r.method()} ${r.url()}`));
    return requests;
  }

  test("empty submit shows a focused error summary and field error", async ({ page }) => {
    await page.goto("/en/early-access");
    await page.getByRole("button", { name: "Check my entry (preview, nothing is sent)" }).click();
    const summary = page.getByTestId("error-summary");
    await expect(summary).toBeFocused();
    await expect(summary).toContainText("Enter your work email.");
    const email = page.getByLabel(/Work email/);
    await expect(email).toHaveAttribute("aria-invalid", "true");
    await summary.getByRole("link", { name: "Enter your work email." }).click();
    await expect(email).toBeFocused();
  });

  test("invalid email is explained in text, not colour alone", async ({ page }) => {
    await page.goto("/tr/erken-erisim");
    await page.getByLabel(/İş e-postası/).fill("ad@ornek");
    await page.getByRole("button", { name: "Girdilerimi kontrol et (önizleme, hiçbir şey gönderilmez)" }).click();
    await expect(page.getByText("E-posta adresini ad@ornek.com biçiminde girin.").first()).toBeVisible();
  });

  test("valid submit sends nothing, stores nothing and says so", async ({ page }) => {
    await page.goto("/en/early-access");
    await page.waitForLoadState("networkidle");
    await expect(page.getByTestId("preview-banner")).toContainText("not sent or stored");
    const requests = await trackRequests(page);

    await page.getByLabel(/Work email/).fill("synthetic.person@example.com");
    await page.getByLabel(/Organisation/).fill("Synthetic Test Org");
    await page.getByLabel(/Send me occasional product updates/).check();
    await page.getByRole("button", { name: "Check my entry (preview, nothing is sent)" }).click();

    const result = page.getByTestId("preview-result");
    await expect(result).toBeFocused();
    await expect(result).toContainText("Preview complete: nothing was submitted");
    await expect(result).toContainText("not sent or stored");
    expect(requests, "the mock form must not make any network request").toEqual([]);
    const stored = await page.evaluate(() => JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage }) + document.cookie);
    expect(stored).not.toContain("synthetic.person");

    await page.getByRole("button", { name: "Start again" }).click();
    await expect(page.getByLabel(/Work email/)).toHaveValue("");
    await expect(page.getByLabel(/Work email/)).toBeFocused();
  });

  test("marketing consent is optional and unticked by default", async ({ page }) => {
    await page.goto("/en/early-access");
    await expect(page.getByLabel(/Send me occasional product updates/)).not.toBeChecked();
  });
});

test.describe("responsive layout", () => {
  for (const width of WIDTHS) {
    test(`no horizontal overflow at ${width}px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      for (const path of ALL_PAGES) {
        await page.goto(path);
        const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
        expect(overflow, `${path} at ${width}px`).toBeLessThanOrEqual(0);
        // Also catch content that is wider than the viewport but clipped by overflow:hidden.
        const clipped = await page.evaluate(() =>
          [...document.querySelectorAll("main *")]
            .filter((el) => !el.closest("[aria-hidden='true']") && el.getClientRects().length > 0)
            .map((el) => ({ el, r: el.getBoundingClientRect() }))
            .filter(({ r }) => r.width > 0 && r.left >= 0 && r.right > window.innerWidth + 0.5)
            .map(({ el, r }) => `${el.tagName} right=${Math.round(r.right)} "${(el.textContent ?? "").trim().slice(0, 40)}"`)
            .slice(0, 5),
        );
        expect(clipped, `${path} at ${width}px`).toEqual([]);
      }
    });
  }

  test("desktop nav is shown at 1200px and the menu button below it", async ({ page }) => {
    await page.setViewportSize({ width: 1200, height: 900 });
    await page.goto("/en");
    await expect(page.getByRole("button", { name: "Open menu" })).toBeHidden();
    await page.setViewportSize({ width: 1199, height: 900 });
    await expect(page.getByRole("button", { name: "Open menu" })).toBeVisible();
  });
});

test.describe("accessibility (axe, WCAG 2.2 A/AA rules)", () => {
  test.use({ bypassCSP: true });
  for (const width of [390, 1440]) {
    for (const path of ["/", ...ALL_PAGES, "/de"]) {
      test(`${path} at ${width}px has no axe violations`, async ({ page }) => {
        await page.setViewportSize({ width, height: 900 });
        await page.goto(path);
        await page.addScriptTag({ path: AXE });
        const violations = await page.evaluate(async () => {
          // @ts-expect-error injected global
          const result = await window.axe.run(document, {
            runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa", "best-practice"] },
          });
          return result.violations.map((v: { id: string; impact: string; nodes: { target: string[] }[] }) => ({
            id: v.id,
            impact: v.impact,
            targets: v.nodes.slice(0, 3).map((n) => n.target.join(" ")),
          }));
        });
        expect(violations).toEqual([]);
      });
    }
  }
});
