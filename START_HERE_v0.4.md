# DocRelay v0.4 — Geliştirmeye başlamadan önce

Bu paket **çalışan uygulama değildir**. Mevcut v0.3 analiz/backlog/kodlama talimatlarını koruyan ve son ödeme/şirketleşme konuşmasını yansıtan yeni başlangıç paketidir. Şirket kaydı, canlı tahsilat, Paddle hesabı veya müşteri başvurusu oluşturulmamıştır.

## Hangi kararlar alındı?

1. **Geliştirmeye şirket açmadan başlanır.** F01 ve ücretsiz demo/pilotlar yapılabilir; gerçek kişisel veri toplamak için uygun veri koruma kontrolleri gerekir.
2. **Paddle Billing**, Türkiye + global için *sandbox geliştirmesinde tercih edilen* ödeme sağlayıcısıdır. Canlı satıcı onayı, bölgesel fiyatlar, komisyonlar, banka/payout, fatura kabulü, vergi ve hukuk incelemesi tamamlanmadan gerçek ödeme açılmaz.
3. **Türkiye:** GVK mükerrer 20/B’nin bu B2B tarayıcı tabanlı SaaS’a uygulanacağı kesin değildir. Müşavirden yazılı görüş/uygunsa GİB özelgesi istenir. Bireysel Paddle başvuru imkânı Türk vergisel mükellefiyet yerine geçmez.
4. **Founding Customer:** Önce ücretsiz ilgi/bekleme listesi. İlk ücretli beta yalnızca **mevcut çalışan özellikler** üzerinden, sözleşme ve vergi/ödeme onaylarından sonra. Bireysel IBAN, kapora, bağış gibi alternatifler otomatik olarak meşru çözüm sayılmaz.
5. **Pazarlama:** TR/EN site, Founding Customer CTA ve *mock* başvuru formu MKT-01 kapsamındadır. Gerçek lead kaydı için ayrı `check-leads` kontrolleri; gerçek checkout için `check-live` gerekir.
6. **Mimari:** .NET 10, Next.js monorepo, 12 domain modülü, `IBillingProvider` sınırı; Paddle önce, gerekirse ileride iyzico için ayrı ADR. Mevcut PRD/SAD/OpenAPI/DB referansları değiştirilmeden korunur.

## İlk gün sıra

1. Özel GitHub `docrelay` repository oluştur, bu ZIP'in **içeriğini** repository köküne aç (`.claude` dahil).
2. `python3 scripts/backlog.py validate` ve `python3 scripts/backlog.py next` çalıştır. Seçim onaylı yürütme planını izler (`docs/backlog/EXECUTION_PLAN.md`).
3. `python3 scripts/check_commercial_readiness.py status` çalıştır. Beklenen: leads **0/2**, live **0/13**; ödeme hâlâ kapalı.
4. `python3 -m unittest discover -s scripts/tests -p 'test_*.py'` çalıştır. Bu yalnızca checklist/konfigürasyon testidir, ödeme entegrasyonu E2E testi değildir.
5. `FIRST_DAY_START.md` ve `INSTALL_CLAUDE_TOOLS.md` yönergeleriyle Claude Code ve GitHub bağlantılarını kur.
6. Claude Code'a yalnızca **F01** yaptır. F01 merge edilince MKT-01 pazarlama sitesine geç; PAY-01/B02 yalnızca bağımlılıkları tamamlandığında sandbox olarak geliştirilsin.

## Yeni dokümanlar

- Ticari mimari kararı: `docs/decisions/ADR-011-paddle-billing-and-founding-customer.md`
- Paddle testleri: `docs/billing/PADDLE_SANDBOX_PLAN.md` ve `WEBHOOK_TEST_MATRIX.md`
- Founding Customer ve TR/EN pazarlama metni: `docs/billing/FOUNDING_CUSTOMER_PROGRAM.md`, `docs/marketing/FOUNDING_COPY_TR_EN.md`
- Hukuk ve ödeme listesi: `docs/compliance/TURKEY_AND_GLOBAL_COMMERCIAL_READINESS.md`, `commercial_gates.json`
- Yeni görevler: `docs/backlog/commercial_workstream.csv` (mevcut 71 görev korunur).

**Güvenlik:** Canlı kredi kartı numarası, API secret, kimlik belgesi ve müşteri dosyalarını repository'ye veya AI plugin'lerine yükleme. `check-live` script'i canlı ödeme açan bir switch değildir.
