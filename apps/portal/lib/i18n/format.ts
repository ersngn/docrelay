import { INTL_LOCALE, type Locale } from "./locales.ts";

/*
 * Locale-aware display formatting (UX §09 TR/EN, UI_Design_System §TR/EN). Display only: values on the
 * wire stay ISO-8601 / minor units. Rules:
 *  - Date-only values (YYYY-MM-DD) are calendar dates and are never converted across time zones.
 *  - Instants need an explicit IANA time zone (user/workspace setting); date-times show the zone.
 *  - Money needs the currency from domain data (billing profile). The UI language never picks a
 *    currency or a billing country.
 */

const DATE_OPTIONS: Record<Locale, Intl.DateTimeFormatOptions> = {
  tr: { day: "2-digit", month: "2-digit", year: "numeric" }, // 30.11.2026
  en: { day: "numeric", month: "short", year: "numeric" }, // Nov 30, 2026
};
const TIME_OPTIONS: Intl.DateTimeFormatOptions = { hour: "numeric", minute: "2-digit", timeZoneName: "short" };

const DATE_ONLY = /^(\d{4})-(\d{2})-(\d{2})$/;
const INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,9})?)?(Z|[+-]\d{2}:\d{2})$/;

export function formatDateOnly(value: string, locale: Locale): string {
  const m = DATE_ONLY.exec(value);
  if (!m) throw new RangeError("Expected a YYYY-MM-DD date");
  const [y, mo, d] = [Number(m[1]), Number(m[2]), Number(m[3])];
  // setUTCFullYear, not Date.UTC: Date.UTC maps years 0-99 to 1900-1999.
  const date = new Date(0);
  date.setUTCFullYear(y, mo - 1, d);
  if (date.getUTCFullYear() !== y || date.getUTCMonth() !== mo - 1 || date.getUTCDate() !== d) throw new RangeError("Not a calendar date");
  // Formatting in UTC keeps the calendar date exactly as given.
  return new Intl.DateTimeFormat(INTL_LOCALE[locale], { ...DATE_OPTIONS[locale], timeZone: "UTC" }).format(date);
}

function toInstant(value: Date | string): Date {
  if (typeof value === "string" && !INSTANT.test(value)) throw new RangeError("Expected an ISO-8601 instant with offset");
  const date = typeof value === "string" ? new Date(value) : value;
  if (Number.isNaN(date.getTime())) throw new RangeError("Invalid instant");
  return date;
}

/** Calendar date of an instant in the given IANA time zone. Throws RangeError for unknown zones. */
export function formatDate(value: Date | string, locale: Locale, timeZone: string): string {
  return new Intl.DateTimeFormat(INTL_LOCALE[locale], { ...DATE_OPTIONS[locale], timeZone }).format(toInstant(value));
}

/** Date and time of an instant in the given IANA time zone, with the zone shown next to it. */
export function formatDateTime(value: Date | string, locale: Locale, timeZone: string): string {
  return new Intl.DateTimeFormat(INTL_LOCALE[locale], { ...DATE_OPTIONS[locale], ...TIME_OPTIONS, hourCycle: locale === "tr" ? "h23" : "h12", timeZone }).format(toInstant(value));
}

export function formatNumber(value: number, locale: Locale, options?: Intl.NumberFormatOptions): string {
  return new Intl.NumberFormat(INTL_LOCALE[locale], options).format(value);
}

/** `ratio` is a fraction (0.45 = 45 %). */
export function formatPercent(ratio: number, locale: Locale, maximumFractionDigits = 0): string {
  return new Intl.NumberFormat(INTL_LOCALE[locale], { style: "percent", maximumFractionDigits }).format(ratio);
}

export interface Money {
  /** Integer amount in the currency's minor unit (API contract); a string for values beyond 2^53. */
  amountMinor: number | bigint | string;
  /** ISO 4217 code from domain data, e.g. "TRY" or "USD". */
  currency: string;
}

export function formatMoney({ amountMinor, currency }: Money, locale: Locale): string {
  if (!/^[A-Z]{3}$/.test(currency)) throw new RangeError("Expected an ISO 4217 currency code");
  if (typeof amountMinor === "number" && !Number.isSafeInteger(amountMinor)) throw new RangeError("Minor units must be a safe integer");
  if (typeof amountMinor === "string" && !/^-?\d{1,30}$/.test(amountMinor)) throw new RangeError("Minor units must be an integer string");
  const format = new Intl.NumberFormat(INTL_LOCALE[locale], { style: "currency", currency });
  const digits = format.resolvedOptions().maximumFractionDigits ?? 2;
  const minor = BigInt(amountMinor);
  const negative = minor < 0n;
  const abs = (negative ? -minor : minor).toString().padStart(digits + 1, "0");
  const major = digits ? `${abs.slice(0, -digits)}.${abs.slice(-digits)}` : abs;
  // A decimal string keeps the value exact (Intl.NumberFormat accepts string decimals).
  return format.format(`${negative ? "-" : ""}${major}` as unknown as number);
}
