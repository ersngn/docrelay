import tokens from "@docrelay/design-tokens/tokens.json";
import { ImageResponse } from "next/og";

import { getDictionary } from "../../../content/index.ts";
import { LOCALES, isLocale } from "../../../lib/routes.ts";

// OpenGraph PLACEHOLDER (MARKETING_PRD): final artwork needs brand/trademark approval. Served as a
// route handler so pageMetadata() can attach a localized alt text (lib/seo.ts).
export const dynamic = "force-static";
export const dynamicParams = false;

export function generateStaticParams() {
  return LOCALES.map((locale) => ({ locale }));
}

const c = { navy: tokens.brand.navy, blue: tokens.brand["relay-blue"], sky: tokens.brand.sky, text: tokens.themes.dark.text, muted: tokens.themes.dark.muted };

export async function GET(_req: Request, { params }: { params: Promise<{ locale: string }> }) {
  const { locale } = await params;
  const dict = getDictionary(isLocale(locale) ? locale : "en");
  return new ImageResponse(
    (
      <div style={{ width: "100%", height: "100%", display: "flex", flexDirection: "column", justifyContent: "space-between", padding: 80, background: c.navy, color: c.text }}>
        <div style={{ display: "flex", alignItems: "center", gap: 20, fontSize: 40, fontWeight: 700 }}>
          <div style={{ width: 56, height: 56, borderRadius: 14, background: c.blue }} />
          DocRelay
        </div>
        <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
          <div style={{ fontSize: 64, fontWeight: 700, lineHeight: 1.1, letterSpacing: -2 }}>{dict.home.hero.titleLead}</div>
          <div style={{ fontSize: 64, fontWeight: 700, lineHeight: 1.1, letterSpacing: -2, color: c.sky }}>{dict.home.hero.titleRest}</div>
        </div>
        <div style={{ fontSize: 26, color: c.muted }}>{dict.meta.previewNotice}</div>
      </div>
    ),
    { width: 1200, height: 630 },
  );
}
