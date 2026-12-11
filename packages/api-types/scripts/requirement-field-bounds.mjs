// Extracts every FieldInput bound from docs/api/openapi.yaml into src/requirement-field-bounds.json (T01 design §10.1).
// The UI rule copy takes its bounds only from that file; test/requirement-field-bounds.test.mjs fails on drift (TM-58).
// Run: pnpm --filter @docrelay/api-types generate:bounds
import { readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

import { load } from "js-yaml";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
export const OPENAPI_PATH = join(root, "../../docs/api/openapi.yaml");
export const BOUNDS_PATH = join(root, "src/requirement-field-bounds.json");

const pick = (schema, keys) => Object.fromEntries(keys.filter((k) => schema[k] !== undefined).map((k) => [k, schema[k]]));
const text = (schema) => pick(schema, ["minLength", "maxLength", "pattern"]);
const range = (schema) => pick(schema, ["minimum", "maximum"]);

export function extractRequirementFieldBounds(openApiYaml) {
  const s = load(openApiYaml).components.schemas;
  const base = s.FileField.properties;
  const fieldsArrays = ["TemplateCreate", "TemplateDraftUpdate", "RequirementsReplace"]
    .map((name) => s[name]?.properties?.fields?.maxItems)
    .filter((v) => v !== undefined);
  if (new Set(fieldsArrays).size !== 1) {
    throw new Error("FieldInput list maxItems is missing or inconsistent across requests");
  }

  const options = s.SingleChoiceConfig.properties.options;
  return {
    types: s.RequirementType.enum,
    fieldsMaxItems: fieldsArrays[0],
    field: {
      fieldKey: text(base.fieldKey),
      label: text(base.label),
      helpText: text(base.helpText),
      position: range(base.position),
    },
    config: {
      file: {
        maxFiles: range(s.FileConfig.properties.maxFiles),
        maxBytes: range(s.FileConfig.properties.maxBytes),
        allowedMime: { ...pick(s.FileConfig.properties.allowedMime, ["minItems", "maxItems"]), enum: s.FileConfig.properties.allowedMime.items.enum },
      },
      short_text: { minLength: range(s.ShortTextConfig.properties.minLength), maxLength: range(s.ShortTextConfig.properties.maxLength) },
      long_text: { minLength: range(s.LongTextConfig.properties.minLength), maxLength: range(s.LongTextConfig.properties.maxLength) },
      number: { scale: range(s.NumberConfig.properties.scale) },
      single_choice: {
        options: pick(options, ["minItems", "maxItems"]),
        value: text(options.items.properties.value),
        label: text(options.items.properties.label),
      },
    },
  };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  writeFileSync(BOUNDS_PATH, JSON.stringify(extractRequirementFieldBounds(readFileSync(OPENAPI_PATH, "utf8")), null, 2) + "\n");
}
