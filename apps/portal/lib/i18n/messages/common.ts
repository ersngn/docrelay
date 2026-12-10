import type { Locale } from "../locales.ts";

/*
 * Labels shared by every frame, including client error boundaries. Small and client-safe: client
 * components may import this namespace directly. EN defines the shape; TR must match it exactly.
 */
const en = {
  brand: "DocRelay",
  skip: "Skip to main content",
  /** Describes the switch button; the visible text is the target language's own name. */
  switchTo: "Change the interface language to English",
  /** Read after a link that opens a new tab (screen readers only). */
  newTab: "(opens in a new tab)",
  /** Recipient frame (pre-auth and verified): product label and footer; never an organisation name. */
  recipientProduct: "DocRelay secure document request",
  recipientFooter: "Your documents are only shared with the organisation that sent this request.",
  /** Theme control (F05 follow-up, W01 D-14): a browser preference only. */
  theme: { label: "Theme", light: "Light", dark: "Dark", system: "System" },
};

export type CommonMessages = typeof en;

const tr: CommonMessages = {
  brand: "DocRelay",
  skip: "Ana içeriğe geç",
  switchTo: "Arayüz dilini Türkçe yap",
  newTab: "(yeni sekmede açılır)",
  recipientProduct: "DocRelay güvenli belge talebi",
  recipientFooter: "Belgeleriniz yalnızca bu talebi gönderen kuruma iletilir.",
  theme: { label: "Tema", light: "Açık", dark: "Koyu", system: "Sistem" },
};

export const common: Record<Locale, CommonMessages> = { tr, en };
