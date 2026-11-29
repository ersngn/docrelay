import assert from "node:assert/strict";
import { test } from "node:test";

import en from "../../content/en.ts";
import tr from "../../content/tr.ts";

type Leaf = { path: string; value: unknown };

function leaves(value: unknown, path = ""): Leaf[] {
  if (Array.isArray(value)) return value.flatMap((v, i) => leaves(v, `${path}[${i}]`));
  if (value && typeof value === "object") {
    return Object.entries(value).flatMap(([k, v]) => leaves(v, path ? `${path}.${k}` : k));
  }
  return [{ path, value }];
}

test("Turkish and English dictionaries have identical structure", () => {
  const enPaths = leaves(en).map((l) => l.path);
  const trPaths = leaves(tr).map((l) => l.path);
  assert.deepEqual(trPaths, enPaths);
});

test("no string is empty and no Turkish string is a copy of English prose", () => {
  const trByPath = new Map(leaves(tr).map((l) => [l.path, l.value]));
  for (const { path, value } of leaves(en)) {
    assert.equal(typeof value, "string", `${path} must be a string`);
    assert.ok((value as string).trim().length > 0, `en.${path} is empty`);
    const trValue = trByPath.get(path) as string;
    assert.ok(trValue.trim().length > 0, `tr.${path} is empty`);
    // Short tokens such as "DocRelay", "01" or "PDF" may legitimately be identical.
    if ((value as string).split(" ").length > 3) {
      assert.notEqual(trValue, value, `tr.${path} looks untranslated`);
    }
  }
});

test("Turkish copy uses Turkish characters (guards against ASCII-only transliteration)", () => {
  const text = leaves(tr).map((l) => l.value).join(" ");
  for (const ch of ["ş", "ğ", "ı", "ü", "ö", "ç", "İ"]) {
    assert.ok(text.includes(ch), `expected "${ch}" in Turkish copy`);
  }
});

// MARKETING_PRD / marketing rules: no prices, social proof, certifications, statistics or payment wording.
const forbidden: [string, RegExp][] = [
  ["price or currency amount", /(?:[$€₺]\s?\d|\d\s?(?:TRY|TL|USD|EUR)\b|\b(?:TRY|USD)\s?\d)/i],
  ["specific speculative prices", /\b(?:399|499|19|24)\s?(?:TL|TRY|\$|USD)|\$\s?(?:19|24)\b/i],
  ["certification claim", /\b(?:ISO\s?27001|SOC\s?2|HIPAA|PCI[- ]DSS)\b/i],
  ["compliance assertion", /\b(?:GDPR|KVKK)[- ](?:compliant|certified|uyumlu|sertifikal)/i],
  ["social proof", /\b(?:testimonial|trusted by|used by \d|customers love|müşterilerimiz diyor|\d+\+?\s?(?:customers|müşteri|teams|ekip|companies|şirket))\b/i],
  ["usage statistics", /\b\d{1,3}(?:[.,]\d{3})+\b|\b\d+\s?%|%\s?\d+/],
  ["uptime claim", /\b(?:uptime|99[.,]9|kesintisiz)\b/i],
  ["payment collection", /\b(?:IBAN|deposit|pre-?order|kapora|ön ödeme|checkout)\b/i],
  ["guarantee language without negation", /\b(?:guaranteed|garantilidir|lifetime discount|ömür boyu indirim)\b/i],
];

for (const [label, pattern] of forbidden) {
  test(`copy contains no ${label}`, () => {
    for (const [locale, dict] of [["en", en], ["tr", tr]] as const) {
      for (const { path, value } of leaves(dict)) {
        assert.doesNotMatch(value as string, pattern, `${locale}.${path}: "${value}"`);
      }
    }
  });
}

test("required Founding Customer statements are present verbatim", () => {
  // Owner copy decision on PR #6: a future programme, not an open registration.
  assert.equal(en.founding.heading, "Explore our founding customer programme");
  assert.equal(tr.founding.heading, "Kurucu müşteri programımızı keşfedin");
  assert.match(en.founding.body, /Registration is not open yet/);
  assert.match(en.founding.body, /interactive preview/);
  assert.match(tr.founding.body, /Kayıtlar henüz açık değil/);
  assert.match(tr.founding.body, /etkileşimli bir önizleme/);
  assert.equal(en.founding.disclaimer, "No payment is collected now. Joining does not guarantee access or discounts.");
  assert.equal(tr.founding.disclaimer, "Şu anda ödeme alınmıyor. Başvuru, ürün erişimi veya indirim garantisi sağlamaz.");
  assert.equal(en.home.hero.title, "Stop chasing documents. Collect everything in one place.");
  assert.equal(tr.home.hero.title, "Evrak peşinde koşmayı bırakın. Belgeleri tek yerden toplayın.");
});

test("form copy states that the preview sends and stores nothing", () => {
  assert.match(en.form.previewBanner, /not sent or stored/i);
  assert.match(en.form.success.body, /not sent or stored/i);
  assert.match(tr.form.previewBanner, /gönderilmez ve saklanmaz/i);
  assert.match(tr.form.success.body, /gönderilmedi ve saklanmadı/i);
  for (const dict of [en, tr]) {
    assert.doesNotMatch(dict.form.success.body, /we (?:emailed|sent|will email)|e-posta gönderdik|kaydınız alındı/i);
  }
});

// Owner review of PR #6: the product is unbuilt, so policies are planned and the list is not open.
test("AI-training statement is worded as a planned policy", () => {
  const enText = en.security.principles.map((p) => p.body).join(" ");
  const trText = tr.security.principles.map((p) => p.body).join(" ");
  assert.ok(enText.includes("We do not plan to use customer documents to train AI models."));
  assert.ok(trText.includes("Müşteri belgelerini yapay zekâ modellerinin eğitimi için kullanmayı planlamıyoruz."));
});

test("preview CTAs invite a form preview, never joining an existing list", () => {
  assert.equal(en.founding.cta, "Preview the early-access form");
  assert.equal(tr.founding.cta, "Erken erişim formunu önizle");
  assert.equal(en.common.getEarlyAccess, "Preview the early-access form");
  assert.equal(tr.common.getEarlyAccess, "Erken erişim formunu önizle");
  assert.match(en.founding.previewStatus, /not sent or stored/i);
  assert.match(tr.founding.previewStatus, /gönderilmez veya saklanmaz/i);
  const joinNow = /\b(?:join the early access list|join our founding customer list|get early access|register your interest|tell us about your process when you join)\b|listesine katıl\b|erken erişim iste\b|ilginizi bildirin|ilginizi bırakın|arasında yer alın/i;
  for (const [locale, dict] of [["en", en], ["tr", tr]] as const) {
    for (const { path, value } of leaves(dict)) {
      assert.doesNotMatch(value as string, joinNow, `${locale}.${path}: "${value}"`);
    }
  }
});

test("security and workflow copy makes no present-tense operational promises", () => {
  // Definitive claims about a running service; planned wording ("designed to", "will", "planned") is required.
  const definitive: RegExp[] = [
    /\bare not used to train\b/i,
    /\b(?:emails|e-postalar) (?:never|asla)\b/i,
    /\bAccess is checked\b/i,
    /\bEvery upload is held back\b/i,
    /\bFiles are kept\b/i,
    /\bare recorded\b/i,
    /\bFiles are checked\b/i,
    /\bReminders stop\b/i,
    /\beğitmek için kullanılmaz\b/i,
    /\bkontrol edilir ve\b/i,
    /\bkaydedilir\b/i,
    /\bbekletilir\b/i,
    /\bhatırlatmalar durur\b/i,
  ];
  const scopes = (d: typeof en) => [
    ...d.security.principles.map((p) => p.body),
    ...d.home.security.points,
    ...d.howItWorks.steps.map((s) => s.body),
    d.howItWorks.reminders.body,
    ...d.features.groups.flatMap((g) => g.items.map((i) => i.body)),
  ];
  for (const [locale, dict] of [["en", en], ["tr", tr]] as const) {
    for (const text of scopes(dict)) {
      for (const pattern of definitive) assert.doesNotMatch(text, pattern, `${locale}: "${text}"`);
    }
  }
});
