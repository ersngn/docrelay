// Generates tests/contracts/requirement-fields/parity.json (T01-T03 cross-engine parity): deterministic text and number
// cases with the verdict of the UI rules on this Node runtime. The .NET unit tests run every case through the production
// codec and must agree. Run: node scripts/requirement-field-parity.ts (from packages/ui).
import { writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

import { checkText, type TextMember } from "../src/requirement-fields/text.ts";
import { parseDecimalInput } from "../src/requirement-fields/values.ts";

export const PARITY_PATH = fileURLToPath(new URL("../../../tests/contracts/requirement-fields/parity.json", import.meta.url));

type Verdict = { ok: true; canonical: string } | { ok: false; code: string };

const CODE_POINTS = [
  ...Array.from({ length: 0x21 }, (_, i) => i), 0x41, 0x61, 0x7e, ...Array.from({ length: 0x22 }, (_, i) => 0x7f + i), 0xa0, 0xad, 0xe9, 0x130, 0x131, 0x15f,
  0x300, 0x301, 0x308, 0x327, 0x34f, 0x5d0, 0x627, 0x661, 0x958, 0x95f, 0x1100, 0x1161, 0x11a8, 0x1680, 0x180e,
  ...Array.from({ length: 0x10 }, (_, i) => 0x2000 + i), 0x2028, 0x2029, 0x202a, 0x202e, 0x202f, 0x205f, 0x2060, 0x2066, 0x2069, 0x212b, 0x2126,
  0x3000, 0x3099, 0xac00, 0xf900, 0xf90a, 0xfb2c, 0xfb1d, 0xfe0f, 0xfeff, 0xfffd, 0xffff, 0x1d15e, 0x1d400, 0x1f1f9, 0x1f600, 0x1f468, 0x20000, 0x2f800, 0xe0001, 0x10ffff,
];

const UNITS_HIGH = String.fromCharCode(0xd800);
const UNITS_LOW = String.fromCharCode(0xdc00);
const MEMBERS: TextMember[] = ["label", "helpText", "optionLabel", "optionValue", "fieldKey"];

const verdict = (r: ReturnType<typeof checkText>): Verdict => (r.ok ? { ok: true, canonical: r.canonical } : { ok: false, code: r.code });
const units = (s: string) => Array.from({ length: s.length }, (_, i) => s.charCodeAt(i));

function textCases() {
  const cases: { id: string; member: TextMember; text: string }[] = [];
  for (const cp of CODE_POINTS) {
    const ch = String.fromCodePoint(cp);
    const hex = cp.toString(16);
    for (const member of ["label", "helpText", "optionLabel", "optionValue"] as const) {
      cases.push({ id: `cp-${hex}-alone`, member, text: ch }, { id: `cp-${hex}-inner`, member, text: `x${ch}y` }, { id: `cp-${hex}-edge`, member, text: `${ch}x${ch}` });
    }
    cases.push({ id: `cp-${hex}-key`, member: "fieldKey", text: `ab${ch}` });
  }
  const r = (n: number, s: string) => s.repeat(n);
  for (const [name, unit] of [["ascii", "a"], ["emoji", "\ud83d\ude00"], ["expands", "\u0958"], ["nfd", "e\u0301"], ["hangul-jamo", "\u1100\u1161"]] as const) {
    for (const n of [79, 80, 81, 158, 159, 160, 161]) {
      for (const member of ["label", "optionLabel", "optionValue"] as const) {
        cases.push({ id: `len-${name}-${n}`, member, text: r(n, unit) }, { id: `len-${name}-${n}-space`, member, text: r(n, unit) + " " });
      }
    }
    for (const n of [1998, 1999, 2000, 2001]) cases.push({ id: `len-${name}-${n}-help`, member: "helpText", text: r(n, unit) });
  }
  for (const [name, sep] of [["crlf", "\r\n"], ["cr", "\r"], ["lf", "\n"], ["tab", "\t"], ["crcrlf", "\r\r\n"]] as const) {
    for (const n of [1997, 1998, 1999]) cases.push({ id: `help-${name}-${n}`, member: "helpText", text: r(1000, "a") + sep + r(n - 1000, "b") });
  }
  for (const member of MEMBERS) {
    cases.push(
      { id: "nul", member, text: "a\u0000b" }, { id: "nul-long", member, text: r(200, "a") + "\u0000" },
      { id: "high", member, text: "a" + UNITS_HIGH }, { id: "low", member, text: UNITS_LOW + "a" }, { id: "swapped", member, text: UNITS_LOW + UNITS_HIGH },
      { id: "nul-and-high", member, text: "\u0000" + UNITS_HIGH }, { id: "empty", member, text: "" }, { id: "w-only", member, text: " \u3000\u0085\u00a0" },
    );
  }
  // Deterministic random mix (LCG, seed 20261211).
  let seed = 20261211;
  const next = () => (seed = (seed * 1103515245 + 12345) % 2147483648);
  for (let i = 0; i < 1000; i++) {
    const length = next() % 13;
    const text = Array.from({ length }, () => String.fromCodePoint(CODE_POINTS[next() % CODE_POINTS.length]!)).join("");
    cases.push({ id: `random-${i}`, member: MEMBERS[i % 4]!, text });
  }
  return cases.map((c, i) => ({ id: `${i}-${c.id}`, member: c.member, units: units(c.text), ui: verdict(checkText(c.member, c.text)) }));
}

function numberCases() {
  const tokens = new Set<string>([
    "0", "-0", "0.0", "-0.0", "1", "-1", "1.5", "1.50", "0.1", "0.000001", "0.0000001", "0.0000010", "999999999999999", "9999999999999999",
    "100000000000000", "1000000000000000", "999999999.999999", "999999999.9999999", "123456789012345.0", "-123456789.123456", "0.3", "1.7",
  ]);
  let seed = 7;
  const next = () => (seed = (seed * 1103515245 + 12345) % 2147483648);
  while (tokens.size < 400) {
    const intDigits = 1 + (next() % 17);
    const fractionDigits = next() % 9;
    let integer = Array.from({ length: intDigits }, () => String(next() % 10)).join("").replace(/^0+(?=.)/, "");
    if (next() % 5 === 0) integer = "0";
    const fraction = Array.from({ length: fractionDigits }, () => String(next() % 10)).join("");
    tokens.add((next() % 3 === 0 ? "-" : "") + integer + (fraction ? "." + fraction : ""));
  }
  return [...tokens].map((token) => {
    const r = parseDecimalInput(token);
    // ui.json: the JSON text the editor sends (JSON.stringify of the emitted number) for an accepted bound.
    return { token, ui: r.ok ? { ok: true, canonical: r.canonical, json: JSON.stringify(Number(r.canonical)) } : { ok: false, code: r.code } };
  });
}

export function buildParityCorpus() {
  return {
    description: "Cross-engine parity corpus (T01-T03). Verdicts of the UI rules (packages/ui) on Node; the .NET tests require the production codec to agree. Finite corpus: parity is shown for these cases only.",
    runtime: { node: process.versions.node, unicode: process.versions.unicode ?? "", icu: process.versions.icu ?? "" },
    text: textCases(),
    numbers: numberCases(),
  };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  writeFileSync(PARITY_PATH, JSON.stringify(buildParityCorpus()) + "\n");
}
