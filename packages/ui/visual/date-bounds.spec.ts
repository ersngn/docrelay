// T01-T03, TM-23: date-only bounds in the real editor under different browser time zones. The displayed value and the
// submitted FieldInput must be exactly the typed YYYY-MM-DD strings, including dates where a local-midnight/UTC
// conversion would change the day. No screenshots (behaviour only).
import { expect, test } from "@playwright/test";

const STORY = "forms-fieldconfigeditor--date-bounds-submitted";
const DATES: [string, string][] = [["2026-01-01", "2026-12-31"], ["2024-02-29", "2024-03-01"], ["2026-03-29", "2026-10-25"], ["0001-01-01", "9999-12-31"]];

for (const timezoneId of ["America/Los_Angeles", "Europe/Istanbul", "Pacific/Kiritimati", "Pacific/Pago_Pago"]) {
  test.describe(`time zone ${timezoneId}`, () => {
    test.use({ timezoneId });

    test("displayed and submitted date bounds equal the typed dates", async ({ page }) => {
      await page.goto(`/iframe.html?id=${STORY}&viewMode=story&globals=theme:light;locale:tr`);
      const earliest = page.getByLabel("En erken tarih");
      const latest = page.getByLabel("En ge\u00e7 tarih");
      await expect(page.getByTestId("submitted")).toContainText('"min":"2025-06-15"');
      for (const [min, max] of DATES) {
        await earliest.fill(min);
        await latest.fill(max);
        await expect(earliest).toHaveValue(min);
        await expect(latest).toHaveValue(max);
        await expect(page.getByTestId("submitted")).toHaveText(JSON.stringify({ schemaVersion: 1, min, max }));
      }
      expect(await page.evaluate(() => Intl.DateTimeFormat().resolvedOptions().timeZone)).toBe(timezoneId);
    });
  });
}
