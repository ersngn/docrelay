import type { Locale } from "../locales.ts";

/*
 * Error boundaries and not-found pages (UX_Screen_Spec.md §09). Client-safe and small: error
 * boundaries are Client Components and import this namespace directly. Messages never contain
 * exception text, digests, identifiers or tokens, and never promise that a retry will succeed.
 */
const en = {
  error: {
    documentTitle: "Error · DocRelay",
    title: "This page couldn't be loaded",
    body: "Something went wrong on our side. Try again. If it keeps happening, reload the page or come back later.",
    retry: "Try again",
    reload: "Reload page",
  },
  notFound: {
    documentTitle: "Not found · DocRelay",
    title: "This page can't be found",
    body: "You can't access this resource or it no longer exists.",
    home: "Go to the portal home",
  },
};

export type ErrorMessages = typeof en;

const tr: ErrorMessages = {
  error: {
    documentTitle: "Hata · DocRelay",
    title: "Bu sayfa yüklenemedi",
    body: "Beklenmeyen bir sorun oluştu. Tekrar deneyin. Sorun sürerse sayfayı yeniden yükleyin veya daha sonra tekrar gelin.",
    retry: "Tekrar dene",
    reload: "Sayfayı yeniden yükle",
  },
  notFound: {
    documentTitle: "Bulunamadı · DocRelay",
    title: "Bu sayfa bulunamadı",
    body: "Bu kaynağa erişemiyorsunuz veya artık mevcut değil.",
    home: "Portal ana sayfasına git",
  },
};

export const errors: Record<Locale, ErrorMessages> = { tr, en };
