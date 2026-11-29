import type { Locale } from "../lib/routes.ts";
import en, { type Dictionary } from "./en.ts";
import tr from "./tr.ts";

const dictionaries: Record<Locale, Dictionary> = { tr, en };

export function getDictionary(locale: Locale): Dictionary {
  return dictionaries[locale];
}

export type { Dictionary };
