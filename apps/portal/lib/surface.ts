import { isLocale } from "./i18n/locales.ts";

export type Surface = "business" | "recipient" | "ops";

/*
 * Portal surface of a path, for boundary frames only (error/not-found chrome). It looks at the area
 * segment after the locale and nothing else, so no workspace id or recipient token is read. It is
 * presentation, never authorization: unknown paths get the neutral frame.
 */
export function surfaceOf(pathname: string): Surface {
  const [, locale, area] = pathname.split("/");
  if (!isLocale(locale)) return "business";
  if (area === "r") return "recipient";
  if (area === "ops") return "ops";
  return "business";
}
