export const PAGES = {
  tr: ["/tr", "/tr/ozellikler", "/tr/nasil-calisir", "/tr/kullanim-alanlari", "/tr/guvenlik", "/tr/erken-erisim"],
  en: ["/en", "/en/features", "/en/how-it-works", "/en/use-cases", "/en/security", "/en/early-access"],
} as const;

export const ALL_PAGES = [...PAGES.tr, ...PAGES.en];
export const WIDTHS = [320, 390, 768, 1200, 1440] as const;
