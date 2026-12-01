import { notFound } from "next/navigation.js";

import { isLocale, type Locale } from "./locales.ts";

/*
 * The `locale` route param as a Locale. Layouts and pages render in parallel, so every segment must
 * validate the param itself instead of trusting the [locale] layout: an unsupported value is a 404.
 */
export function localeParam(value: string): Locale {
  if (!isLocale(value)) notFound();
  return value;
}
