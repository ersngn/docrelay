import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";

/*
 * Generated stable identifiers (T01 design §10.3): fieldKey and option values are derived once from the label when the
 * field or option is created and are never changed by later label edits (the editor enforces that). Turkish letters
 * are transliterated by an explicit table (no locale-sensitive case mapping); other letters lose their diacritics; the
 * result is ASCII `^[a-z][a-z0-9_]*$` of at most 80 code points including a uniqueness suffix.
 */
const TURKISH: Record<string, string> = {
  "ç": "c", "Ç": "c", "ğ": "g", "Ğ": "g", "ı": "i", "İ": "i",
  "ö": "o", "Ö": "o", "ş": "s", "Ş": "s", "ü": "u", "Ü": "u",
};

export function slugify(label: string): string {
  const transliterated = Array.from(label, (ch) => TURKISH[ch] ?? ch).join("");
  const ascii = transliterated.normalize("NFD").replace(/[̀-ͯ]/g, "");
  return ascii
    .replace(/[A-Z]/g, (c) => String.fromCharCode(c.charCodeAt(0) + 32))
    .replace(/[^a-z0-9]+/g, "_")
    .replace(/^_+|_+$/g, "");
}

function unique(base: string, existing: readonly string[], max: number): string {
  const taken = new Set(existing);
  const fit = (stem: string, suffix: string) => stem.slice(0, max - suffix.length).replace(/_+$/, "") + suffix;
  let candidate = fit(base, "");
  for (let n = 2; taken.has(candidate); n++) candidate = fit(base, `_${n}`);
  return candidate;
}

function generate(label: string, existing: readonly string[], n: number, fallback: string, max: number): string {
  const slug = slugify(label);
  const base = slug === "" ? `${fallback}_${n}` : /^[a-z]/.test(slug) ? slug : `${fallback}_${slug}`;
  return unique(base, existing, max);
}

export const generateFieldKey = (label: string, existingKeys: readonly string[], n: number) =>
  generate(label, existingKeys, n, "field", bounds.field.fieldKey.maxLength);

export const generateOptionValue = (label: string, existingValues: readonly string[], n: number) =>
  generate(label, existingValues, n, "option", bounds.config.single_choice.value.maxLength);
