# DocRelay — Product Backlog & User Stories v0.1

15 Kasım 2026 | Planlama taslağı

## Kapsam ve tahmin

Kaynaklar: PRD v0.1, UX Screen Spec v0.1, SAD v0.1, Database Design v0.1 ve API Specification / Endpoint Catalog v0.1. 36 Figma frame içinden 33 ana ekran traceability kapsamındadır. Ekran verileri ve dark/TR alternatif durumları açık.

P0 = tam MVP lansman kapsamı; P1 = V2; P2 = V3; Conditional = sağlayıcı/persistence kararı bekleyen 8 operasyon. P0 içindeki teknik enabler ve spike kayıtları da story seviyesinde planlanır. Story point göreli karmaşıklıktır; saatler bağımsız kaba tahmindir. Tek geliştirici, 2 haftalık sprint, 75 saat brüt üretken kapasite, %20 risk rezervi, 60 saat planlı üst sınır. Aynı sprint bağımlılıkları sıralıdır. Story birden fazla sprintte alt görevler halinde yürütülebilir; sprint sütunu bitiş sprintidir. SP yalnız story kapanış sprintinde sayılır. Story point ve alt görev saatleri ayrı toplamlanır; parent + child saatleri birlikte toplanmaz.

## Sprint planı

| Sprint | Üzerinde çalışılan Story | Kapanış SP | Saat |
|---|---|---:|---:|
| S01 | F01, F02 | 13 | 50 |
| S02 | F03, F04 | 16 | 60 |
| S03 | F05, D01, I01 | 13 | 59 |
| S04 | I01, I02, W01 | 15 | 51 |
| S05 | B01, B02, G04 | 13 | 58 |
| S06 | G04, I04, N01 | 18 | 58 |
| S07 | U01, W02, C01 | 13 | 52 |
| S08 | T01, T02, T03 | 13 | 58 |
| S09 | T03, K01, A01 | 13 | 57 |
| S10 | A01, K02, K03 | 18 | 57 |
| S11 | A02, A03, R00 | 13 | 59 |
| S12 | R00, D02, D03 | 11 | 59 |
| S13 | D03, R01, R02 | 21 | 56 |
| S14 | W03, W04, D04 | 13 | 59 |
| S15 | D04, R03, K04 | 13 | 55 |
| S16 | K04, N02, N03 | 13 | 57 |
| S17 | N03, H01, I03, C02 | 18 | 60 |
| S18 | C02, C03, K05 | 13 | 51 |
| S19 | K05, X01 | 16 | 48 |
| S20 | B03, P01 | 8 | 56 |
| S21 | P01, P02, H03 | 16 | 53 |
| S22 | H03, G01 | 16 | 47 |
| S23 | G02, H02, G05 | 11 | 60 |
| S24 | G05, H04, H05 | 15 | 50 |
| S25 | G03, G06 | 13 | 52 |

## Milestones

- M1 — Secure skeleton: Sprint 4 sonu (~8 hafta); gates: F01, F02, F03, F04, F05, I02, W01.

- M2 — Core demo (synthetic data): Sprint 17 sonu (~34 hafta); gates: R03, K04, N03, H01.

- M3 — Controlled pilot: Sprint 24 sonu (~48 hafta); gates: G05, G04, G01, G02.

- M4 — TR + global GA: Sprint 25 sonu (~50 hafta); gates: G06.



## Definition of Ready

- Aktör, iş değeri, acceptance criteria, dependency ve endpoint/screen referansları net.

- Migration/ADR, provider sözleşmesi veya security blocker varsa story Ready olmaz.

- Tahmin ekip tarafından onaylanır, 13 SP kapsamlar ayrıştırılır.

## Definition of Done

- Domain, authorization ve validation testleri; runtime PostgreSQL/RLS integration testleri; contract diff ve ilgili E2E geçer.

- TR/EN, responsive, loading/empty/error, keyboard ve uygun focus kontrol edilir.

- PII, token veya dosya içeriği loglanmaz; migration, rollback, observability ve doküman güncellenir.

- PR review veya solo geliştirici için bağımsız güvenlik gözden geçirmesi; staging demo ve kabul kanıtı.

- No-go: yüksek/kritik güvenlik açığı, restore doğrulaması yok, veri aktarım/ödeme belirsizliği.

## Açık kararlar / riskler

- API–DB farkları: draft settings/default reminder, version counters, marketing consent, session recent auth, privacy approver ve backup cleanup. F02/F03 ile tasarım; ilgili story migration ile uygular.

- 8 koşullu endpoint dış sağlayıcı seçimi sonrası yeniden planlanır; GA için temel yardım ve manuel incident/abuse runbook zorunlu kalır.

- Veri residency, fiyat, provider, retention, OTP/TTL ve marka onayı; canlı veri/ödemeden önce G04 ve B02.

- Figma limitinden kalan örnek veri senkronizasyonu ve UI varyasyonları F05/G05 altında kapanır.

- 8–12 haftalık önceki tahmin tüm sözleşme ve güvenlik kapsamı için geçerli değil; bu plan tek geliştirici için revize tahmindir. Pilot ve dış onay süreleri paralel/yavaş olabilir.

## Story catalogue

### F01 — Solution ve CI temeli

**Foundation · MVP · P0 · 5 SP · 18 h · S01–S01**

Geliştirici olarak modüler solution ve kalite kapılarını kurmak istiyorum; böylece modüllerin bağımsız test edilebilmesi.

Bağımlılıklar: — | PRD: NFR-08, NFR-09 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Temiz checkout ile build/test pipeline çalışır

- [ ] Modüller yalnız izinli Contracts referanslarıyla haberleşir

- [ ] Secret ve test verisi repoya girmez

**Technical tasks**

- [ ] F01-T01 · 8h · S01 · .NET 10 hosts ve Next.js workspace oluştur

- [ ] F01-T02 · 5h · S01 · Architecture testleri ve CI pipeline ekle

- [ ] F01-T03 · 5h · S01 · Docker local PostgreSQL ve storage ortamını dokümante et

Test trace: Story-specific acceptance criteria



### F02 — Database migration ve tenant transaction

**Foundation · MVP · P0 · 8 SP · 32 h · S01–S01**

Geliştirici olarak tenant-aware DbContext ve RLS kurmak istiyorum; böylece çapraz tenant veri sızıntısını önlemek.

Bağımlılıklar: F01 | PRD: FR-004, NFR-07 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] RLS runtime rolünde zorunludur

- [ ] Tenant context yoksa sorgu fail closed

- [ ] Connection pool tekrar kullanımında A verisi B'ye görünmez

**Technical tasks**

- [ ] F02-T01 · 14h · S01 · Modül schema migration ve runtime/migration rollerini ayır

- [ ] F02-T02 · 10h · S01 · Transaction-local workspace context ve EF filter kur

- [ ] F02-T03 · 8h · S01 · Composite tenant FK ve negatif SQL testleri yaz

Test trace: AT-02, AT-05, API-02



### F03 — API pipeline ve sözleşme

**Foundation · MVP · P0 · 8 SP · 30 h · S02–S02**

Geliştirici olarak ortak API altyapısı kurmak istiyorum; böylece frontend ile tutarlı hata ve mutasyon davranışı.

Bağımlılıklar: F01, F02 | PRD: NFR-09, FR-004 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] 401/403 redirect yerine ProblemDetails döner

- [ ] Stale/missing If-Match 412/428

- [ ] Aynı idempotency anahtarı farklı payload ile 409

- [ ] Cursor tenant/filtreye bağlıdır

**Technical tasks**

- [ ] F03-T01 · 14h · S02 · Minimal API route groups ve CQRS pipeline

- [ ] F03-T02 · 9h · S02 · ProblemDetails, resx, ETag, cursor ve idempotency store

- [ ] F03-T03 · 7h · S02 · OpenAPI diff CI ve TS tip üretimi

Test trace: API-04, API-08, API-09, API-23, API-24



### F04 — Outbox, inbox ve job runtime

**Foundation · MVP · P0 · 8 SP · 30 h · S02–S02**

Geliştirici olarak dayanıklı asenkron işlem altyapısı kurmak istiyorum; böylece retry sırasında yan etkileri kontrol etmek.

Bağımlılıklar: F02, F03 | PRD: FR-054, NFR-09 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Transaction rollback outbox bırakmaz

- [ ] Duplicate event ikinci business effect üretmez

- [ ] Worker crash sonrası lease süresi dolunca iş devam eder

- [ ] Poison job redacted DLQ'ya gider

**Technical tasks**

- [ ] F04-T01 · 14h · S02 · Transactional outbox ve inbox implementasyonu

- [ ] F04-T02 · 9h · S02 · Fenced worker leases ve backoff

- [ ] F04-T03 · 7h · S02 · Job status/Location ve fault-injection testleri

Test trace: AT-07



### F05 — UI shell, TR/EN ve erişilebilirlik

**Foundation · MVP · P0 · 8 SP · 30 h · S03–S03**

İşletme kullanıcısı olarak responsive uygulamada kendi dilimde gezinmek istiyorum; böylece tutarlı ve anlaşılır kullanım.

Bağımlılıklar: F01 | PRD: FR-031, FR-005, NFR-06 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] TR/EN route ve metinler düzenli kalır

- [ ] Klavye focus ve 320px mobile overflow testleri geçer

- [ ] Loading/empty/error durumları ortak bileşenlerle görünür

**Technical tasks**

- [ ] F05-T01 · 14h · S03 · Design token ve React component library

- [ ] F05-T02 · 9h · S03 · Business/recipient/admin layout ve route guard

- [ ] F05-T03 · 7h · S03 · i18n, error boundary ve accessibility testleri

Test trace: AT-11, API-24



### D01 — Private storage ve dosya taraması spike

**Documents · MVP · P0 · 5 SP · 20 h · S03–S03**

Geliştirici olarak depolama ve tarama sağlayıcısını doğrulamak istiyorum; böylece güvenli immutable dosya hattını seçmek.

Bağımlılıklar: F01, F04 | PRD: FR-041, NFR-07 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Versioned staging ve exact-version read kanıtlanır

- [ ] Scanner timeout fail closed

- [ ] Cloud region/DPA kararı gerçek müşteri verisi öncesi onaylanır

**Technical tasks**

- [ ] D01-T01 · 9h · S03 · Local S3 compatible proof ve scanner sandbox

- [ ] D01-T02 · 6h · S03 · IAM/CORS/TTL testleri

- [ ] D01-T03 · 5h · S03 · Provider/region ADR ve maliyet notu

Test trace: API-10



### I01 — Kayıt ve e-posta doğrulama

**Identity · MVP · P0 · 5 SP · 20 h · S03–S04**

Owner olarak hesap açıp e-postamı doğrulamak istiyorum; böylece güvenli biçimde başlamamı sağlamak.

Bağımlılıklar: F03, F04, F05 | PRD: FR-001 | UX: AUTH-01, AUTH-02, AUTH-03

API: Register, VerifyEmail, ResendVerification, GetBusinessCsrf

**Acceptance criteria**

- [ ] Kayıt yanıtı hesap varlığını açıklamaz

- [ ] Süreli doğrulama tokenı tek kez tüketilir

- [ ] Doğrulanmamış hesap hassas operasyon yapamaz

**Technical tasks**

- [ ] I01-T01 · 9h · S03 · Identity user/token provider ve email outbox

- [ ] I01-T02 · 6h · S04 · Signup ve verification UI

- [ ] I01-T03 · 5h · S04 · Rate limit ve token log redaction

Test trace: AT-01



### I02 — Giriş, çıkış ve oturum

**Identity · MVP · P0 · 5 SP · 20 h · S04–S04**

Üye olarak güvenli giriş ve oturum kapatma istiyorum; böylece hesabımı korumak.

Bağımlılıklar: I01 | PRD: FR-001 | UX: AUTH-01, BUS-17

API: SignIn, SignOut

**Acceptance criteria**

- [ ] Doğru parola ve doğrulama geçerli session üretir

- [ ] Hatalı giriş generic hata ve rate limit verir

- [ ] Çıkışta session iptal edilir ve CSRF denetlenir

**Technical tasks**

- [ ] I02-T01 · 9h · S04 · Cookie session, CSRF ve session rotation

- [ ] I02-T02 · 6h · S04 · Login UI ve BFF auth

- [ ] I02-T03 · 5h · S04 · Redirect/401 ve session revoke testleri

Test trace: AT-01, API-01, API-04



### W01 — Workspace onboarding ve seçim

**Workspaces · MVP · P0 · 5 SP · 20 h · S04–S04**

Owner olarak işletmemi oluşturup seçmek istiyorum; böylece tenant bağlamında çalışmak.

Bağımlılıklar: I02, F02 | PRD: FR-002, FR-004 | UX: AUTH-04, BUS-17

API: ListWorkspaces, CreateWorkspace, GetWorkspace

**Acceptance criteria**

- [ ] Üyelik ve owner atomik oluşur

- [ ] TR/EN, ülke/saat dilimi validasyonu geçer

- [ ] Üye olmayan workspace görünmez

**Technical tasks**

- [ ] W01-T01 · 9h · S04 · Workspace aggregate ve membership

- [ ] W01-T02 · 6h · S04 · Onboarding wizard ve switcher

- [ ] W01-T03 · 5h · S04 · Tenant resolution testi

Test trace: AT-01



### B01 — Plan, trial, entitlements ve kota

**Billing · MVP · P0 · 8 SP · 32 h · S05–S05**

Owner olarak plan limitleri içinde trial başlatmak istiyorum; böylece tüketimi öngörülebilir kılmak.

Bağımlılıklar: W01, F02, F04 | PRD: FR-063, FR-064, FR-065 | UX: BUS-01, BUS-18

API: ListEligiblePrices, GetSubscription, GetUsage

**Acceptance criteria**

- [ ] 14 gün trial seeded price ile oluşur

- [ ] TR TRY ve global USD uygun ülke ile seçilir

- [ ] Reserved/committed kota race safe

- [ ] Mevcut teslim politikası yeni activation'dan ayrılır

**Technical tasks**

- [ ] B01-T01 · 14h · S05 · Versioned price seeds / trial provisioning

- [ ] B01-T02 · 10h · S05 · Usage ledger ve reservations

- [ ] B01-T03 · 8h · S05 · Usage UI ve concurrent quota tests

Test trace: AT-10, API-07



### B02 — Ödeme sağlayıcısı feasibility

**Billing · MVP · P0 · 5 SP · 18 h · S05–S05**

Owner olarak TR ve global ödeme akışını doğrulamak istiyorum; böylece iki pazarda yasal tahsilat yapabilmek.

Bağımlılıklar: B01 | PRD: FR-063, NFR-10 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Sandbox checkout TR ve global country/currency doğrular

- [ ] Fatura/vergi/iade ve provider kabulü belgelenir

- [ ] Hukuki/finans gate onaysız live ödeme açılmaz

**Technical tasks**

- [ ] B02-T01 · 8h · S05 · Provider abstraction POC ve fiscal flow

- [ ] B02-T02 · 5h · S05 · Checkout consent/terms gereksinimi

- [ ] B02-T03 · 5h · S05 · Provider ADR ve sandbox evidence

Test trace: Story-specific acceptance criteria



### G04 — TR/global hukuk, marka ve pricing kararı

**Launch · MVP · P0 · 5 SP · 18 h · S05–S06**

Ürün sahibi olarak iki pazarın lansman koşullarını onaylamak istiyorum; böylece hukuki ve ticari riskleri azaltmak.

Bağımlılıklar: B02, D01 | PRD: NFR-10, FR-063 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Marka/domain araştırması ve karar kaydı

- [ ] KVKK/GDPR veri akışı ve aktarım sözleşmeleri hukukçuya sunulur

- [ ] Saklama/OTP/limit/fiyat ve vergi politikaları onaylanır

**Technical tasks**

- [ ] G04-T01 · 8h · S05 · Data flow/DPA/subprocessor ve privacy notice

- [ ] G04-T02 · 5h · S06 · TR/EN terms ve billing policy

- [ ] G04-T03 · 5h · S06 · Go/no-go onay kaydı

Test trace: Story-specific acceptance criteria



### I04 — MFA, cihaz oturumları ve step-up

**Identity · MVP · P0 · 8 SP · 28 h · S06–S06**

Üye olarak hassas işlemler için ek doğrulama yapmak istiyorum; böylece hesap ele geçirme riskini azaltmak.

Bağımlılıklar: I02 | PRD: FR-001, NFR-07 | UX: AUTH-01, BUS-17

API: VerifySignInMfa, ListSessions, RevokeSession, BeginMfaSetup, ConfirmMfa, DisableMfa, StepUp

**Acceptance criteria**

- [ ] MFA challenge session'a bağlı ve rate limited

- [ ] İptal edilen session yeni işlem yapamaz

- [ ] Step-up süresi/eylemi server-side doğrulanır

**Technical tasks**

- [ ] I04-T01 · 13h · S06 · MFA secret protection ve session marker

- [ ] I04-T02 · 8h · S06 · Cihaz listesi ve security UI

- [ ] I04-T03 · 7h · S06 · Replay, brute force, cookie audience testleri

Test trace: AT-14



### N01 — Davet e-postası ve teslimat worker

**Automation · MVP · P0 · 5 SP · 20 h · S06–S06**

Geliştirici olarak TR/EN daveti güvenilir biçimde göndermek istiyorum; böylece alıcının doğru linki almasını sağlamak.

Bağımlılıklar: F04, W01 | PRD: FR-050, FR-054 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Locale ve due date doğru

- [ ] Token ve PII loglanmaz

- [ ] Provider timeout belirsizse retry/reconcile politikası duplicate riskini kontrol eder

**Technical tasks**

- [ ] N01-T01 · 9h · S06 · Email provider adapter ve protected link handoff

- [ ] N01-T02 · 6h · S06 · Local fake provider/template

- [ ] N01-T03 · 5h · S06 · Retry, bounce ve uncertain delivery testleri

Test trace: AT-11



### U01 — İşlem geçmişi ve audit standardı

**Audit · MVP · P0 · 5 SP · 20 h · S07–S07**

Admin olarak kritik işlemleri izlemek istiyorum; böylece hesap verebilirlik ve güvenlik sağlamak.

Bağımlılıklar: F03, W01 | PRD: FR-062, NFR-07 | UX: BUS-05, BUS-14

API: ListActivity

**Acceptance criteria**

- [ ] Actor, time, resource, outcome ve correlation ID görünür

- [ ] Ham token veya belge içeriği yok

- [ ] Append-only runtime role

- [ ] Tenant scope enforced

**Technical tasks**

- [ ] U01-T01 · 9h · S07 · Audit sink ve event schema

- [ ] U01-T02 · 6h · S07 · Activity UI

- [ ] U01-T03 · 5h · S07 · Redaction ve mutation denial tests

Test trace: API-26



### W02 — Workspace ayarları

**Workspaces · MVP · P0 · 3 SP · 12 h · S07–S07**

Admin olarak işletme tercihlerini düzenlemek istiyorum; böylece talep varsayılanlarını yönetmek.

Bağımlılıklar: W01 | PRD: FR-002, FR-005 | UX: BUS-17, BUS-19

API: UpdateWorkspace, GetWorkspaceSettings, UpdateWorkspaceSettings

**Acceptance criteria**

- [ ] Yetkili değişiklik ETag ile korunur

- [ ] Varsayılanlar mevcut aktif talepleri sessizce değiştirmez

**Technical tasks**

- [ ] W02-T01 · 5h · S07 · Settings handlers ve default reminder migration

- [ ] W02-T02 · 4h · S07 · Settings form

- [ ] W02-T03 · 3h · S07 · Invalid zone ve stale ETag testleri

Test trace: Story-specific acceptance criteria



### C01 — Contact CRUD ve arama

**Contacts · MVP · P0 · 5 SP · 20 h · S07–S07**

Member olarak alıcılarımı kaydetmek ve filtrelemek istiyorum; böylece her talebi tekrar veri girmeden oluşturmak.

Bağımlılıklar: W01, F03 | PRD: FR-010, FR-061 | UX: BUS-09

API: ListContacts, CreateContact, GetContact, UpdateContact, ArchiveContact, RestoreContact

**Acceptance criteria**

- [ ] Contact türü ve e-posta geçerli

- [ ] Archive mevcut Collection snapshotını değiştirmez

- [ ] Cursor/filter tenant scoped

**Technical tasks**

- [ ] C01-T01 · 9h · S07 · Contact aggregate ve index

- [ ] C01-T02 · 6h · S07 · Contacts list/detail UI

- [ ] C01-T03 · 5h · S07 · Duplicate/archive/tenant testleri

Test trace: AT-01



### T01 — Universal requirement config

**Templates · MVP · P0 · 8 SP · 28 h · S08–S08**

Member olarak dosya ve bilgi alanları tanımlamak istiyorum; böylece sektörden bağımsız şablonlar oluşturmak.

Bağımlılıklar: F03, W01 | PRD: FR-014 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Altı alan türü geçerli config ile saklanır

- [ ] Geçersiz tür/JSON/limit 400 veya 422

- [ ] Server ve UI aynı discriminated contractı kullanır

**Technical tasks**

- [ ] T01-T01 · 13h · S08 · Typed field config ve validator

- [ ] T01-T02 · 8h · S08 · Field editor shared React component

- [ ] T01-T03 · 7h · S08 · Schema/version ve precision testleri

Test trace: Story-specific acceptance criteria



### T02 — Şablon kütüphanesi ve taslak

**Templates · MVP · P0 · 5 SP · 22 h · S08–S08**

Member olarak şablon oluşturmak ve düzenlemek istiyorum; böylece tekrarlı talepleri standartlaştırmak.

Bağımlılıklar: T01, F05 | PRD: FR-013, FR-016 | UX: BUS-03, BUS-11, BUS-12

API: ListTemplates, CreateTemplate, GetTemplate, UpdateTemplateMetadata, ListTemplateVersions, GetTemplateVersion, CreateTemplateDraft, GetTemplateDraft, ReplaceTemplateFields

**Acceptance criteria**

- [ ] Draft kaydedilip yeniden açılır

- [ ] Field key/position benzersiz

- [ ] Yetki ve stale version denetlenir

**Technical tasks**

- [ ] T02-T01 · 10h · S08 · Template aggregate ve revision migration

- [ ] T02-T02 · 7h · S08 · Library/Builder UI

- [ ] T02-T03 · 5h · S08 · Draft editing ve conflict testleri

Test trace: Story-specific acceptance criteria



### T03 — Yayınlama ve snapshot

**Templates · MVP · P0 · 5 SP · 18 h · S08–S09**

Member olarak şablonu yayımlayıp çoğaltmak istiyorum; böylece mevcut talepleri bozmadan yeniden kullanmak.

Bağımlılıklar: T02 | PRD: FR-015, FR-016 | UX: BUS-11, BUS-12

API: PublishTemplate, ArchiveTemplate, DuplicateTemplate

**Acceptance criteria**

- [ ] Published sürüm değiştirilemez

- [ ] Clone bağımsız draft açar

- [ ] Archive yeni seçimden kalkar ama geçmiş referans korunur

**Technical tasks**

- [ ] T03-T01 · 8h · S08 · Immutable revision / duplicate handlers

- [ ] T03-T02 · 5h · S09 · Publish/archive UI

- [ ] T03-T03 · 5h · S09 · Snapshot invariant testleri

Test trace: Story-specific acceptance criteria



### K01 — Collection draft ve builder

**Collections · MVP · P0 · 8 SP · 32 h · S09–S09**

Member olarak alıcı seçip taslak oluşturmak istiyorum; böylece talebimi kaybetmeden düzenlemek.

Bağımlılıklar: C01, T03, W02 | PRD: FR-020, FR-022, FR-015 | UX: BUS-03, BUS-05

API: CreateCollectionDraft, GetCollection, UpdateCollectionDraft, ReplaceDraftRequirements, PreviewCollection

**Acceptance criteria**

- [ ] Draft alıcıya görünmez

- [ ] Template snapshot bağımsızdır

- [ ] Draft delivery/OTP/reminder ayarları saklanır

- [ ] Preview yan etkisiz ve gerçek recipient alanlarını gösterir

**Technical tasks**

- [ ] K01-T01 · 14h · S09 · Draft settings migration ve aggregate

- [ ] K01-T02 · 10h · S09 · Dört adımlı builder, autosave/ETag

- [ ] K01-T03 · 8h · S09 · Preview ve refresh E2E

Test trace: AT-01, API-06



### A01 — Davet bağlantısı ve iptal

**Access · MVP · P0 · 5 SP · 20 h · S09–S10**

Member olarak süreli güvenli bağlantı üretmek ve iptal etmek istiyorum; böylece sadece ilgili alıcının erişmesini sağlamak.

Bağımlılıklar: K01, F03 | PRD: FR-030, FR-032, FR-024 | UX: BUS-05

API: GetCollectionAccess, RotateCollectionAccess, RevokeCollectionAccess

**Acceptance criteria**

- [ ] Token hash saklanır, response/log'a ham token sızmaz

- [ ] Rotation önceki epoch'u geçersiz kılar

- [ ] Expiry due date'den bağımsızdır

**Technical tasks**

- [ ] A01-T01 · 9h · S09 · Link grant service ve safe delivery contract

- [ ] A01-T02 · 6h · S09 · Access settings UI

- [ ] A01-T03 · 5h · S10 · Token leakage/expiry testleri

Test trace: AT-09, API-05, API-26



### K02 — Talebi gönderme ve quota

**Collections · MVP · P0 · 8 SP · 32 h · S10–S10**

Member olarak taslağı aktive edip davet oluşturmak istiyorum; böylece alıcının belge teslimini başlatmak.

Bağımlılıklar: K01, A01, B01, N01 | PRD: FR-022, FR-024, FR-050, FR-065 | UX: BUS-03, BUS-05

API: SendCollection

**Acceptance criteria**

- [ ] Send atomik olarak quota, active state, link ve outbox oluşturur

- [ ] Son slot yarışında sadece biri kazanır

- [ ] Aynı key tekrarında aynı receipt

- [ ] Draft expiry due date'den ayrı

**Technical tasks**

- [ ] K02-T01 · 14h · S10 · Activation coordinator ve reservation ledger

- [ ] K02-T02 · 10h · S10 · Review/send UI

- [ ] K02-T03 · 8h · S10 · Race, rollback ve email dispatch testleri

Test trace: AT-01, AT-10, API-06, API-07, API-08



### K03 — Liste, filtre ve detay

**Collections · MVP · P0 · 5 SP · 20 h · S10–S10**

Member olarak taleplerin durumunu ve eksikleri görmek istiyorum; böylece öncelikli işlemleri belirlemek.

Bağımlılıklar: K01 | PRD: FR-023, FR-061, FR-024 | UX: BUS-02, BUS-05, BUS-07

API: ListCollections, GetRequirement, GetCollectionActivity

**Acceptance criteria**

- [ ] Required accepted/N/A hesabı belirli kurala bağlı

- [ ] Overdue UTC ve timezone ile hesaplanır

- [ ] Filtre/cursor kaynak kapsamını korur

**Technical tasks**

- [ ] K03-T01 · 9h · S10 · Read models ve keyset query

- [ ] K03-T02 · 6h · S10 · Collection list/detail UI

- [ ] K03-T03 · 5h · S10 · Pagination ve progress testleri

Test trace: API-23



### A02 — Recipient exchange ve OTP

**Access · MVP · P0 · 8 SP · 30 h · S11–S11**

Recipient olarak davet bağlantısıyla hesabım olmadan erişmek istiyorum; böylece güvenli ve kolay teslim yapmak.

Bağımlılıklar: A01, K02, I04 | PRD: FR-030, FR-036, FR-032 | UX: REC-01, REC-05

API: GetRecipientCsrf, ExchangeRecipientLink, VerifyRecipientOtp, ResendRecipientOtp, RevokeRecipientSession

**Acceptance criteria**

- [ ] Kapsamı tek Collection

- [ ] OTP deneme/süre/yenileme sınırlı

- [ ] Business/platform cookie kabul edilmez

- [ ] Revoke sonrası yeni issuance yok

**Technical tasks**

- [ ] A02-T01 · 14h · S11 · Recipient scheme, exchange, hashed challenge ve live epoch

- [ ] A02-T02 · 9h · S11 · OTP mobile UI

- [ ] A02-T03 · 7h · S11 · Audience ve abuse testleri

Test trace: AT-02, AT-09, API-01, API-04, API-05, API-25



### A03 — Checklist ve teslim özeti

**Access · MVP · P0 · 5 SP · 20 h · S11–S11**

Recipient olarak istenenleri ve ilerlememi görmek istiyorum; böylece hangi adımı tamamlamam gerektiğini bilmek.

Bağımlılıklar: A02, K03, F05 | PRD: FR-031, FR-034, FR-035 | UX: REC-02, REC-03, REC-04, REC-05

API: GetRecipientCollection, GetRecipientSummary, GetRecipientRequirement

**Acceptance criteria**

- [ ] Required/optional, formats ve due date gösterilir

- [ ] Accepted/in-review/missing ayrılır

- [ ] Reload aynı authorized veriyi gösterir

- [ ] Diğer alıcı metadata yok

**Technical tasks**

- [ ] A03-T01 · 9h · S11 · Scoped query DTO ve mobile checklist/summary

- [ ] A03-T02 · 6h · S11 · Privacy notice ve localized states

- [ ] A03-T03 · 5h · S11 · Mobile E2E

Test trace: AT-03, AT-11



### R00 — Dosya teslimi taslağı

**Collections · MVP · P0 · 3 SP · 12 h · S11–S12**

Recipient olarak dosya yüklemeden önce bir teslim girişimi açmak istiyorum; böylece resumable upload ve sahiplik sınırını korumak.

Bağımlılıklar: A03 | PRD: FR-033, FR-035 | UX: REC-03

API: BeginFileSubmission, ListRecipientDraftSubmissions, AbandonFileSubmission

**Acceptance criteria**

- [ ] Attempt aynı requirement ve recipient lineage'a bağlıdır

- [ ] Draft başka alıcıya açılamaz

- [ ] Abandon sonrası yeni upload grant yok

**Technical tasks**

- [ ] R00-T01 · 5h · S11 · Draft attempt lifecycle ve ownership lock

- [ ] R00-T02 · 4h · S11 · Upload UI state bağla

- [ ] R00-T03 · 3h · S12 · Resume ve wrong-parent testleri

Test trace: AT-03



### D02 — Upload init, transfer ve finalize

**Documents · MVP · P0 · 8 SP · 32 h · S12–S12**

Recipient olarak dosyalarımı güvenli biçimde yüklemek istiyorum; böylece API üzerinden ağır dosya taşımamak.

Bağımlılıklar: D01, A02, B01, R00 | PRD: FR-032, FR-033, FR-040, NFR-03 | UX: REC-03

API: InitializeUpload, GetUploadStatus, FinalizeUpload, AbortUpload

**Acceptance criteria**

- [ ] Boyut/MIME/kota rezervasyonu kontrol edilir

- [ ] Finalize exact storage version/hash doğrular

- [ ] Replay ikinci file/ledger kaydı üretmez

- [ ] Abort ve timeout rezervasyonu bırakır

**Technical tasks**

- [ ] D02-T01 · 14h · S12 · Signed upload ve staging session

- [ ] D02-T02 · 10h · S12 · Progress/retry/cancel UI

- [ ] D02-T03 · 8h · S12 · Overwrite, checksum ve expiry testleri

Test trace: AT-03, AT-10, API-10, API-11, API-12, API-25



### D03 — Malware scan ve karantina

**Documents · MVP · P0 · 8 SP · 32 h · S12–S13**

İşletme kullanıcısı olarak yalnız temiz dosyaları incelemek istiyorum; böylece zararlı içeriğe maruz kalmamak.

Bağımlılıklar: D02, F04 | PRD: FR-041, FR-042, NFR-07 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Signature/MIME/AV kontrolleri başarısızsa quarantine

- [ ] Timeout erişim vermez

- [ ] Exact bytes temiz alana taşınır

- [ ] Stale event güncel submission'ı bozmaz

**Technical tasks**

- [ ] D03-T01 · 14h · S12 · Isolated scanner worker ve clean storage policy

- [ ] D03-T02 · 10h · S12 · Scan result events ve quarantine lifecycle

- [ ] D03-T03 · 8h · S13 · EICAR kontrollü fixture ve timeout testleri

Test trace: AT-03, AT-04, API-10, API-11, API-12



### R01 — File submission ve sürümler

**Collections · MVP · P0 · 8 SP · 30 h · S13–S13**

Recipient olarak bir gereksinime belge seti teslim etmek istiyorum; böylece eksik veya hatalı belgeyi düzeltebilmek.

Bağımlılıklar: D03, A03 | PRD: FR-033, FR-044, FR-035 | UX: REC-03, REC-05

API: GetRecipientSubmission, SubmitFileAttempt

**Acceptance criteria**

- [ ] Birden çok temiz veya pending-scan file aynı attempt'a bağlanır

- [ ] Mixed ownership atomik reddedilir

- [ ] ReadyForReview yalnız tüm dosyalar temizken

- [ ] Yeni attempt eskiyi ezmez

**Technical tasks**

- [ ] R01-T01 · 14h · S13 · Submission aggregate ve file linkage

- [ ] R01-T02 · 9h · S13 · Mobile upload attempt UX

- [ ] R01-T03 · 7h · S13 · Race, abandon ve version tests

Test trace: AT-03, AT-06, API-12, API-13



### R02 — Scalar teslim ve validasyon

**Collections · MVP · P0 · 5 SP · 18 h · S13–S13**

Recipient olarak metin sayı tarih veya seçim yanıtlamak istiyorum; böylece belge harici bilgileri göndermek.

Bağımlılıklar: A03, T01 | PRD: FR-014, FR-034 | UX: REC-04

API: SubmitAnswer

**Acceptance criteria**

- [ ] Yanlış tür/limit reddedilir

- [ ] Valid yanıt yeni submission üretir

- [ ] Önceki attempt korunur

- [ ] Sonuç review kuyruğuna yansır

**Technical tasks**

- [ ] R02-T01 · 8h · S13 · Typed value validation ve scalar submission

- [ ] R02-T02 · 5h · S13 · Mobile form

- [ ] R02-T03 · 5h · S13 · Decimal/date/choice E2E

Test trace: API-14, API-24



### W03 — Ekip ve davet

**Workspaces · MVP · P0 · 5 SP · 22 h · S14–S14**

Admin olarak üyelerimi davet etmek ve davet durumunu izlemek istiyorum; böylece iş yükünü paylaşmak.

Bağımlılıklar: W01, I02, F04 | PRD: FR-003 | UX: AUTH-04, BUS-16

API: ListMembers, GetMember, ListInvitations, InviteMember, GetInvitation, ResendInvitation, RevokeInvitation, AcceptInvitation

**Acceptance criteria**

- [ ] Davet süreli ve iptal edilebilir

- [ ] E-posta/tenant/rol eşleşmeden kabul olmaz

- [ ] Tekrar kabul duplicate membership üretmez

**Technical tasks**

- [ ] W03-T01 · 10h · S14 · Invitation version migration ve token hash

- [ ] W03-T02 · 7h · S14 · Team UI ve accept flow

- [ ] W03-T03 · 5h · S14 · Expiry, replay ve race testleri

Test trace: Story-specific acceptance criteria



### W04 — Rol ve kaynak yetkileri

**Workspaces · MVP · P0 · 8 SP · 28 h · S14–S14**

Owner olarak üyelerin erişimlerini değiştirmek istiyorum; böylece belgeleri gerektiği kadar paylaşmak.

Bağımlılıklar: W03, I04 | PRD: FR-003, FR-004 | UX: BUS-16

API: UpdateMemberRole, RemoveMember, UpdateMemberPermissions, TransferOwner

**Acceptance criteria**

- [ ] Viewer mutasyon yapamaz

- [ ] Member scope dışı kaynaklara erişemez

- [ ] Owner transfer step-up ve audit gerektirir

- [ ] Son owner kaldırılamaz

**Technical tasks**

- [ ] W04-T01 · 13h · S14 · Permission resolver ve resource policy

- [ ] W04-T02 · 8h · S14 · Team permission UI

- [ ] W04-T03 · 7h · S14 · Role revoke/download TTL ve last owner testleri

Test trace: AT-05, AT-14, API-02, API-03



### D04 — Yetkili dosya önizleme ve indirme

**Documents · MVP · P0 · 5 SP · 20 h · S14–S15**

Reviewer olarak temiz belgeye güvenli erişmek istiyorum; böylece dosyayı inceleyebilmek.

Bağımlılıklar: D03, R01, W04 | PRD: FR-045, FR-042 | UX: BUS-05, BUS-07, BUS-15, REC-03

API: GetDocumentMetadata, AuthorizeDocumentDownload, AuthorizeRecipientDownload

**Acceptance criteria**

- [ ] Quarantined/pending dosyada grant yok

- [ ] Her issuance current scope ve epoch kontrol eder

- [ ] Kısa TTL ve audit uygulanır

- [ ] Untrusted inline preview izole edilir

**Technical tasks**

- [ ] D04-T01 · 9h · S14 · Download grant ve safe preview

- [ ] D04-T02 · 6h · S15 · Review viewer ve recipient own-file action

- [ ] D04-T03 · 5h · S15 · Cross-tenant ve revoked link testleri

Test trace: AT-03, AT-05, AT-14, API-02, API-03, API-11, API-26



### R03 — Review kuyruğu ve karar

**Collections · MVP · P0 · 8 SP · 30 h · S15–S15**

Reviewer olarak belgeleri kabul veya gerekçeli reddetmek istiyorum; böylece eksiklerin kapanmasını sağlamak.

Bağımlılıklar: R01, R02, D04, K03 | PRD: FR-042, FR-043, FR-044, FR-025 | UX: BUS-06, BUS-07

API: ListReviewQueue, GetReviewDetail, ReviewSubmission

**Acceptance criteria**

- [ ] Yalnız güncel ready attempt incelenir

- [ ] Reject reason zorunlu

- [ ] Parallel review tek karar verir

- [ ] Tüm required accepted veya yetkili N/A olduğunda tamamlanır

**Technical tasks**

- [ ] R03-T01 · 14h · S15 · Review handler ve completion invariant

- [ ] R03-T02 · 9h · S15 · Queue/detail UI ve rejection dialog

- [ ] R03-T03 · 7h · S15 · Concurrency, stale scan ve completion testleri

Test trace: AT-03, AT-06, AT-08, API-09, API-14, API-15



### K04 — Atama, son tarih ve yaşam döngüsü

**Collections · MVP · P0 · 8 SP · 30 h · S15–S16**

Admin olarak talebi güncellemek, kapatmak ve yeniden açmak istiyorum; böylece değişen süreçleri güvenle yönetmek.

Bağımlılıklar: K02, R03 | PRD: FR-024, FR-025, FR-026 | UX: BUS-05

API: ChangeCollectionDueDate, AssignCollection, CompleteCollection, CancelCollection, ReopenCollection, ArchiveCollection, MarkNotApplicable

**Acceptance criteria**

- [ ] Outstanding required varsa normal complete reddedilir

- [ ] Override ve N/A gerekçe+yetki ister

- [ ] Cancel alıcı oturumunu sonlandırır

- [ ] Reopen yeni epoch ve audit üretir

**Technical tasks**

- [ ] K04-T01 · 14h · S15 · State machine ve resource guards

- [ ] K04-T02 · 9h · S16 · Detail action modals

- [ ] K04-T03 · 7h · S16 · Terminal state, override, quota ve revocation testleri

Test trace: AT-08, AT-09, API-15



### N02 — Reminder policy ve preview

**Automation · MVP · P0 · 5 SP · 20 h · S16–S16**

Admin olarak hatırlatma kurallarını ayarlamak istiyorum; böylece alıcıları gereksiz mesajla rahatsız etmemek.

Bağımlılıklar: K02, N01, W02 | PRD: FR-051, FR-052, FR-053 | UX: BUS-05, BUS-13

API: ListReminderPolicies, CreateReminderPolicy, GetReminderPolicy, UpdateReminderPolicy, GetCollectionReminderPolicy, UpdateCollectionReminderPolicy, PreviewReminder

**Acceptance criteria**

- [ ] Timezone/DST ve sıra validasyonu

- [ ] Preview yalnız bekleyen/reddedilen required öğeleri içerir

- [ ] Review bekleyen veya terminal için dispatch yok

**Technical tasks**

- [ ] N02-T01 · 9h · S16 · Policy/rules aggregate ve scheduler

- [ ] N02-T02 · 6h · S16 · Automation UI

- [ ] N02-T03 · 5h · S16 · DST, preview ve empty eligibility testleri

Test trace: API-16



### N03 — Reminder dispatch ve delivery log

**Automation · MVP · P0 · 8 SP · 28 h · S16–S17**

Member olarak eksik için manuel/otomatik hatırlatma ve teslim takibi yapmak istiyorum; böylece manuel belge takibini azaltmak.

Bağımlılıklar: N02, R03, F04 | PRD: FR-052, FR-053, FR-054, FR-055 | UX: BUS-05, BUS-13, BUS-14

API: SendReminder, ListNotifications, GetNotification, ListDeliveryAttempts, ReceiveEmailWebhook

**Acceptance criteria**

- [ ] Dispatch öncesi eligibility tekrar kontrol edilir

- [ ] Terminal/accepted/in-review öğeler yeniden istenmez

- [ ] Signed webhook dedup

- [ ] Provider outcome log güvenli redacted

**Technical tasks**

- [ ] N03-T01 · 13h · S16 · Reminder worker ve unique schedule occurrence

- [ ] N03-T02 · 8h · S16 · Activity delivery UI

- [ ] N03-T03 · 7h · S17 · Duplicate/crash/out-of-order webhook tests

Test trace: AT-07, AT-08, API-16, API-18



### H01 — Dashboard ve ürün metrikleri

**Reporting · MVP · P0 · 5 SP · 20 h · S17–S17**

Member olarak işlem bekleyen talepleri görmek istiyorum; böylece iş yükünü önceliklendirmek.

Bağımlılıklar: K03, R03, U01 | PRD: FR-060, FR-061 | UX: BUS-01

API: GetDashboard

**Acceptance criteria**

- [ ] Aktif/geciken/in-review/tamamlanan sayılar tanımlı durumlarla uyumlu

- [ ] Scope filtreleri korunur

- [ ] Projection lag gösterilir

- [ ] PII analytics'e düşmez

**Technical tasks**

- [ ] H01-T01 · 9h · S17 · Reporting projections ve rebuild

- [ ] H01-T02 · 6h · S17 · Dashboard KPI/attention UI

- [ ] H01-T03 · 5h · S17 · Metric reconciliation testleri

Test trace: Story-specific acceptance criteria



### I03 — Parola kurtarma ve profil

**Identity · MVP · P0 · 5 SP · 20 h · S17–S17**

Üye olarak hesap erişimimi kurtarmak ve profilimi düzenlemek istiyorum; böylece hesap yönetimini self-service yapmak.

Bağımlılıklar: I02 | PRD: FR-001, FR-005 | UX: AUTH-03, AUTH-04, BUS-17

API: RequestPasswordReset, ResetPassword, GetProfile, UpdateProfile, ChangePassword

**Acceptance criteria**

- [ ] Reset yanıtı hesap keşfine izin vermez

- [ ] Reset token tekrar kullanılamaz

- [ ] Dil/saat dilimi ve marketing tercihi kalıcı olur

- [ ] Parola değişiminde belirlenen oturumlar iptal edilir

**Technical tasks**

- [ ] I03-T01 · 9h · S17 · Marketing preference migration

- [ ] I03-T02 · 6h · S17 · Identity reset ve password handlers

- [ ] I03-T03 · 5h · S17 · Settings ve recovery UI

Test trace: AT-11



### C02 — Contact grupları

**Contacts · MVP · P0 · 5 SP · 18 h · S17–S18**

Member olarak alıcı grupları oluşturmak istiyorum; böylece toplu talepleri kolaylaştırmak.

Bağımlılıklar: C01 | PRD: FR-012 | UX: BUS-10

API: ListContactGroups, CreateContactGroup, GetContactGroup, UpdateContactGroup, DeleteContactGroup, ListGroupMembers, AddGroupMembers, RemoveGroupMember

**Acceptance criteria**

- [ ] Grup üyeleri aynı tenant'tan

- [ ] Duplicate ekleme tekrar kayıt üretmez

- [ ] Grup silme contact silmez

**Technical tasks**

- [ ] C02-T01 · 8h · S17 · Group aggregate ve join constraints

- [ ] C02-T02 · 5h · S17 · Group UI

- [ ] C02-T03 · 5h · S18 · Membership validation testleri

Test trace: Story-specific acceptance criteria



### C03 — CSV içe aktarma

**Contacts · MVP · P0 · 8 SP · 32 h · S18–S18**

Member olarak CSV ile alıcıları önizleyip eklemek istiyorum; böylece toplu veri girişini hızlandırmak.

Bağımlılıklar: C01, F04, D01 | PRD: FR-011 | UX: BUS-10

API: UploadContactCsv, GetContactImport, ValidateContactImport, ListContactImportRows, CommitContactImport

**Acceptance criteria**

- [ ] CSV staging/size/tür kontrolünden geçer

- [ ] Mapping satır hatalarını gösterir

- [ ] Commit başarılı satırları yeniden oluşturmaz

- [ ] Formula injection güvenli export ile önlenir

**Technical tasks**

- [ ] C03-T01 · 14h · S18 · Import version migration ve CSV parser

- [ ] C03-T02 · 10h · S18 · Mapping/preview/commit UI

- [ ] C03-T03 · 8h · S18 · Partial retry ve cleanup testleri

Test trace: API-17



### K05 — Batch oluşturma ve retry

**Collections · MVP · P0 · 8 SP · 32 h · S18–S19**

Member olarak bir şablonu çok sayıda alıcıya göndermek istiyorum; böylece manuel işi azaltmak.

Bağımlılıklar: K02, C02 | PRD: FR-021, FR-016 | UX: BUS-02, BUS-04, BUS-08

API: ListBatches, PreviewBatch, CreateBatch, GetBatch, ListBatchItems, RetryBatchItems

**Acceptance criteria**

- [ ] 50 alıcıya 50 izole talep

- [ ] Preview quota ve invalid alıcıları gösterir

- [ ] Retry yalnız failed items işler

- [ ] Başarılılar duplicate olmaz

**Technical tasks**

- [ ] K05-T01 · 14h · S18 · Batch job ve per-item reservation

- [ ] K05-T02 · 10h · S19 · Batch create/detail UI

- [ ] K05-T03 · 8h · S19 · Partial failure ve retry testleri

Test trace: AT-02, API-17



### X01 — ZIP export ve güvenli erişim

**Exports · MVP · P0 · 8 SP · 30 h · S19–S19**

Member olarak yetkili belgeleri paket olarak indirmek istiyorum; böylece tamamlanan işleri dışa aktarmak.

Bağımlılıklar: D04, F04, K03 | PRD: FR-046, FR-045 | UX: BUS-05, BUS-08, BUS-15

API: ListExports, CreateExport, GetExport, AuthorizeExportDownload, RevokeExport

**Acceptance criteria**

- [ ] 202 job status poll

- [ ] Yalnız clean authorized version snapshot

- [ ] ZIP path traversal engellenir

- [ ] Revoke sonrası yeni grant yok ve TTL cleanup

**Technical tasks**

- [ ] X01-T01 · 14h · S19 · Export worker ve safe filenames/artifact store

- [ ] X01-T02 · 9h · S19 · Export drawer/list

- [ ] X01-T03 · 7h · S19 · Revoke/delete ve quota tests

Test trace: API-20



### B03 — Checkout, webhook ve abonelik

**Billing · MVP · P0 · 8 SP · 32 h · S20–S20**

Owner olarak abonelik satın almak ve yönetmek istiyorum; böylece planımı kesintisiz kullanmak.

Bağımlılıklar: B02, I04, F04 | PRD: FR-063, FR-065 | UX: BUS-18

API: CreateCheckout, CreateBillingPortal, CancelSubscription, ListInvoices, ReceiveBillingWebhook

**Acceptance criteria**

- [ ] Redirect tek başına paid vermez

- [ ] Raw signed webhook durable inbox ve dedup

- [ ] Out-of-order reconcile

- [ ] Grace mevcut alıcıyı beklenmedik kilitlemez

**Technical tasks**

- [ ] B03-T01 · 14h · S20 · Provider handlers, reconciliation ve invoice mapping

- [ ] B03-T02 · 10h · S20 · Billing UI

- [ ] B03-T03 · 8h · S20 · Webhook replay/tampering ve cancellation tests

Test trace: API-18, API-19



### P01 — Retention ve deletion pipeline

**Workspaces · MVP · P0 · 8 SP · 32 h · S20–S21**

Owner olarak saklama politikasını tanımlayıp güvenli silmek istiyorum; böylece veri minimizasyonu sağlamak.

Bağımlılıklar: D03, U01, F04, I04 | PRD: FR-062, NFR-10 | UX: BUS-19

API: PreviewRetention, UpdateRetention

**Acceptance criteria**

- [ ] Preview yan etkisiz

- [ ] Politika değişikliği mevcut snapshotı sessizce değiştirmez

- [ ] Worker hold ve kapsamı yeniden kontrol eder

- [ ] Staging/version/backup cleanup ayrı izlenir

**Technical tasks**

- [ ] P01-T01 · 14h · S20 · Retention policy ve deletion saga

- [ ] P01-T02 · 10h · S20 · Dry-run settings UI

- [ ] P01-T03 · 8h · S21 · Legal gate ve crash/retry tests

Test trace: AT-12, API-21



### P02 — Privacy request ve legal hold

**Workspaces · MVP · P0 · 8 SP · 32 h · S21–S21**

Owner olarak veri taleplerini ve yasal saklamayı yönetmek istiyorum; böylece yetkili ve izlenebilir işlem yapmak.

Bağımlılıklar: P01, W04 | PRD: FR-062, NFR-10 | UX: BUS-19

API: ListPrivacyRequests, CreatePrivacyRequest, GetPrivacyRequest, ApprovePrivacyRequest, DenyPrivacyRequest, ListLegalHolds, CreateLegalHold, GetLegalHold, ReleaseLegalHold

**Acceptance criteria**

- [ ] Silme step-up ve bağımsız approver gerektirir

- [ ] Hold varsa silme engellenir

- [ ] Kayıtlı subject scope dışına çıkılmaz

- [ ] Backup cleanup durumu yanlış tamamlandı göstermez

**Technical tasks**

- [ ] P02-T01 · 14h · S21 · Approval/grants/version migration ve controlled reasons

- [ ] P02-T02 · 10h · S21 · Privacy queue/hold UI

- [ ] P02-T03 · 8h · S21 · Dual-control ve deletion race tests

Test trace: AT-12, API-21



### H03 — Ayrı platform admin kimliği

**Reporting · MVP · P0 · 8 SP · 28 h · S21–S22**

Platform Admin olarak operasyon paneline ayrı kimlikle giriş yapmak istiyorum; böylece tenant erişimi ile kontrol düzlemini ayırmak.

Bağımlılıklar: I04, F03 | PRD: FR-004, NFR-07 | UX: ADM-01, ADM-03, ADM-04

API: GetPlatformCsrf, SignInPlatform, VerifyPlatformMfa, StepUpPlatform, SignOutPlatform

**Acceptance criteria**

- [ ] Platform MFA zorunlu

- [ ] Business cookie kabul edilmez

- [ ] Privilege step-up ve redacted audit

- [ ] Dosya içeriğine genel erişim yok

**Technical tasks**

- [ ] H03-T01 · 13h · S21 · Separate policy/session scheme ve admin grants

- [ ] H03-T02 · 8h · S22 · Admin sign-in flow

- [ ] H03-T03 · 7h · S22 · Audience ve privilege tests

Test trace: API-01, API-22



### G01 — Security hardening ve abuse önleme

**Launch · MVP · P0 · 8 SP · 32 h · S22–S22**

Sistem sahibi olarak yayın öncesi riskleri kapatmak istiyorum; böylece müşteri verisini korumak.

Bağımlılıklar: W04, A02, D04, R03, H03 | PRD: FR-004, NFR-07 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Tenant/recipient/platform negatif testleri geçer

- [ ] Rate limit ve abuse testleri çalışır

- [ ] Kritik/yüksek bulgu açık kalmaz

- [ ] Dış pentest kapsamı kaydedilir

**Technical tasks**

- [ ] G01-T01 · 14h · S22 · Threat model ve security regression

- [ ] G01-T02 · 10h · S22 · WAF/CSP/secret rotation/safe upload

- [ ] G01-T03 · 8h · S22 · Pentest ve remediation gate

Test trace: AT-04, AT-05



### G02 — Observability, backup ve restore

**Launch · MVP · P0 · 8 SP · 32 h · S23–S23**

Sistem sahibi olarak sistemi izlemek ve geri yüklemek istiyorum; böylece kesintileri ve veri kaybını azaltmak.

Bağımlılıklar: F04, D03, P01 | PRD: NFR-01, NFR-04, NFR-08 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Alert scan/job/reminder lag çalışır

- [ ] Restore RPO<=24h RTO<=8h hedefiyle ölçülür

- [ ] Metadata ve object version tutarlılığı doğrulanır

- [ ] Log PII içermez

**Technical tasks**

- [ ] G02-T01 · 14h · S23 · OpenTelemetry dashboards ve alerts

- [ ] G02-T02 · 10h · S23 · IaC backups ve restore runbook

- [ ] G02-T03 · 8h · S23 · DR rehearsal

Test trace: AT-13



### H02 — Yardım merkezi

**Reporting · MVP · P0 · 3 SP · 10 h · S23–S23**

Üye olarak destek ve yardım içeriğine erişmek istiyorum; böylece temel sorunları self-service çözmek.

Bağımlılıklar: F05 | PRD: — | UX: BUS-20

API: ListHelpArticles

**Acceptance criteria**

- [ ] TR/EN temel rehber ve iletişim yolu görünür

- [ ] Harici support yoksa sahte ticket/status gösterilmez

**Technical tasks**

- [ ] H02-T01 · 4h · S23 · Static/help content adapter

- [ ] H02-T02 · 3h · S23 · Help UI ve onboarding guide

- [ ] H02-T03 · 3h · S23 · Locale kontrolü

Test trace: Story-specific acceptance criteria



### G05 — Pilot ve UX doğrulama

**Launch · MVP · P0 · 5 SP · 24 h · S23–S24**

Ürün sahibi olarak gerçek iş akışını iki pazarda gözlemlemek istiyorum; böylece ürün değerini doğrulamak.

Bağımlılıklar: G01, G02, G04, R03, N03, H01 | PRD: NFR-06, FR-031 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] TR ve EN pilotta consent/permission tamamlanır

- [ ] 5-8 moderasyonlu test ve bulgular kayıtlı

- [ ] First request/time to completion ölçülür

- [ ] Kritik usability kusuru kapatılır

**Technical tasks**

- [ ] G05-T01 · 11h · S23 · Pilot script ve safe demo data

- [ ] G05-T02 · 7h · S23 · 3-5 ofis hedefi ve feedback

- [ ] G05-T03 · 6h · S24 · Dark/TR/empty/error tasarım açıklarını tamamla

Test trace: Story-specific acceptance criteria



### H04 — Platform workspace ve billing operasyonu

**Reporting · MVP · P0 · 5 SP · 22 h · S24–S24**

Platform Admin olarak workspace durumunu ve abonelikleri yönetmek istiyorum; böylece olaylara kontrollü müdahale etmek.

Bağımlılıklar: H03, B03, U01 | PRD: FR-062, NFR-08 | UX: ADM-01, ADM-02, ADM-04

API: GetPlatformDashboard, ListPlatformWorkspaces, GetPlatformWorkspace, SuspendWorkspace, RestoreWorkspace, ReconcileWorkspaceBilling

**Acceptance criteria**

- [ ] Suspend/restore reason ve step-up

- [ ] Reconcile provider state ile

- [ ] Dashboard gerçek aggregate veriler

- [ ] Dosya ve raw token görünmez

**Technical tasks**

- [ ] H04-T01 · 10h · S24 · Control-plane endpoints, safe projections

- [ ] H04-T02 · 7h · S24 · ADM-01/02 UI

- [ ] H04-T03 · 5h · S24 · Suspension/reconcile and permission tests

Test trace: API-26



### H05 — Job operasyonları ve privacy audit

**Reporting · MVP · P0 · 5 SP · 22 h · S24–S24**

Platform Admin olarak başarısız job ve privacy kayıtlarını takip etmek istiyorum; böylece işleri güvenli şekilde kurtarmak.

Bağımlılıklar: H03, P02, F04 | PRD: FR-062, NFR-08 | UX: ADM-03, ADM-04

API: ListPlatformJobs, GetPlatformJob, RetryPlatformJob, ListPlatformPrivacyRequests, ListPlatformAudit

**Acceptance criteria**

- [ ] Retry allowlist ve lease fencing kullanır

- [ ] Raw payload yok

- [ ] Admin audit değiştirilemez

- [ ] Privacy metadata minumum kapsamda

**Technical tasks**

- [ ] H05-T01 · 10h · S24 · Job ops adapters ve audit read model

- [ ] H05-T02 · 7h · S24 · ADM-03/04 UI

- [ ] H05-T03 · 5h · S24 · Unauthorized retry ve data redaction tests

Test trace: API-22, API-26



### G03 — Performans ve contract regression

**Launch · MVP · P0 · 8 SP · 30 h · S25–S25**

Geliştirici olarak uçtan uca sistem kapasitesini ölçmek istiyorum; böylece yayın risklerini azaltmak.

Bağımlılıklar: K05, C03, N03, X01, H01, B03, H04, H05 | PRD: NFR-02, NFR-03, NFR-05, NFR-09 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] 20 RPS/50 burst ve 100 tenant fixture ile p95 hedefi raporlanır

- [ ] API-01..26 ve AT-01..14 sonuçları kaydedilir

- [ ] 25 MB upload retry ve scan p95 hedefi doğrulanır

**Technical tasks**

- [ ] G03-T01 · 14h · S25 · CI E2E/load fixtures ve contract conformance

- [ ] G03-T02 · 9h · S25 · Query tuning ve worker capacity

- [ ] G03-T03 · 7h · S25 · Release evidence oluştur

Test trace: Story-specific acceptance criteria



### G06 — Production deployment ve eşzamanlı lansman

**Launch · MVP · P0 · 5 SP · 22 h · S25–S25**

Sistem sahibi olarak TR ve global ürünü güvenle yayına almak istiyorum; böylece ücretli müşteri kabul etmek.

Bağımlılıklar: G03, G05, B03, H02 | PRD: NFR-01, NFR-10, FR-063 | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Rollback ve smoke test hazır

- [ ] TR/EN landing, fatura, destek, privacy ve trial akışı çalışır

- [ ] Tüm go/no-go gate'leri onaylı

- [ ] Kritik bulguda release durur

**Technical tasks**

- [ ] G06-T01 · 10h · S25 · IaC production ve secrets

- [ ] G06-T02 · 7h · S25 · Release checklist/rollback/on-call

- [ ] G06-T03 · 5h · S25 · Landing pages ve funnel tracking

Test trace: Story-specific acceptance criteria



### Z01 — Support entegrasyonu

**Conditional · Conditional · Conditional · 5 SP · 20 h · Unscheduled**

Üye olarak destek talebi açıp durumunu izlemek istiyorum; böylece yardım süreçlerini takip etmek.

Bağımlılıklar: H02 | PRD: — | UX: BUS-20

API: CreateSupportRequest, GetSupportStatus

**Acceptance criteria**

- [ ] Provider ve veri işleme koşulları onaylı

- [ ] Ticket idempotent oluşturulur

- [ ] Fail durumda kullanıcıya dürüst hata gösterilir

**Technical tasks**

- Support provider ADR ve adapter

- Ticket/status UI

- Redacted error ve retry testleri

Test trace: Story-specific acceptance criteria



### Z02 — Incident ve alert yönetimi

**Conditional · Conditional · Conditional · 8 SP · 30 h · Unscheduled**

Platform Admin olarak olayları ve uyarı eşiklerini yönetmek istiyorum; böylece operasyon müdahalesini izlemek.

Bağımlılıklar: H05, G02 | PRD: NFR-08 | UX: ADM-01, ADM-03

API: ListIncidents, CreateIncident, ResolveIncident, GetIncident, SetAlertThreshold

**Acceptance criteria**

- [ ] Harici provider/onaylı persistence bulunur

- [ ] Incident state geçişleri auditli

- [ ] Threshold yetkisi ve step-up doğrulanır

**Technical tasks**

- Monitoring/incident adapter

- ADM incident/threshold UI

- Permission ve provider outage tests

Test trace: Story-specific acceptance criteria



### Z03 — Abuse case management

**Conditional · Conditional · Conditional · 5 SP · 20 h · Unscheduled**

Platform Admin olarak kötüye kullanım vakalarını incelemek istiyorum; böylece spam ve phishing riskini azaltmak.

Bağımlılıklar: H04, G01 | PRD: NFR-07 | UX: ADM-04

API: ListAbuseCases

**Acceptance criteria**

- [ ] Vaka kaynağı ve izinli metadata tanımlanır

- [ ] Dosya içeriği yok

- [ ] Liste erişimi ayrı policy ile sınırlandırılır

**Technical tasks**

- Abuse provider veya persistence ADR

- Case list UI

- Redaction ve permission tests

Test trace: Story-specific acceptance criteria



### V01 — Recurring Collection

**Growth · V2 · P1 · 8 SP · 32 h · Unscheduled**

Admin olarak aylık veya yıllık taleplerin otomatik açılmasını sağlamak istiyorum; böylece tekrar eden manuel işi azaltmak.

Bağımlılıklar: N03, K05, B01 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] DST ve takvim recurrence doğru

- [ ] Duplicate schedule tek talep üretir

- [ ] Kota dolduğunda açıklanabilir sonuç

**Technical tasks**

- Recurrence aggregate ve worker

- Rule UI

- DST ve quota testleri

Test trace: Story-specific acceptance criteria



### V02 — Koşullu requirement

**Growth · V2 · P1 · 8 SP · 32 h · Unscheduled**

Member olarak yanıtlara göre ek belge istemek istiyorum; böylece dinamik süreç kurmak.

Bağımlılıklar: T03, R02 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Kural graph döngüsüz

- [ ] Invisible required alan tamamlanmayı engellemez

- [ ] Snapshot değişmez

**Technical tasks**

- Versioned condition DSL

- Builder preview

- Dependency ve re-evaluation tests

Test trace: Story-specific acceptance criteria



### V03 — Recipient inbox

**Growth · V2 · P1 · 8 SP · 32 h · Unscheduled**

Recipient olarak aynı işletmeden gelen taleplerimi tek yerde görmek istiyorum; böylece birden çok linki takip etmemek.

Bağımlılıklar: A02, A03 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Doğrulanmış alıcı kimliği ile yalnız kendi talepleri görünür

- [ ] Cross-workspace birleşim yok

- [ ] Revoke etkilidir

**Technical tasks**

- Recipient identity/grant model ADR

- Inbox UI

- Multi-grant security tests

Test trace: Story-specific acceptance criteria



### V04 — Drive ve OneDrive relay

**Growth · V2 · P1 · 8 SP · 40 h · Unscheduled**

Admin olarak kabul edilen dosyaları harici depoya aktarmak istiyorum; böylece arşivleme emeğini azaltmak.

Bağımlılıklar: X01, R03 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] OAuth scope minimum

- [ ] Yalnız authorized clean version aktarılır

- [ ] Retry duplicate oluşturmamayı hedefler

- [ ] Transfer durumu görünür

**Technical tasks**

- Provider adapters ve token vault

- Destination configuration UI

- Retry/revoke tests

Test trace: Story-specific acceptance criteria



### V05 — Workspace branding

**Growth · V2 · P1 · 5 SP · 20 h · Unscheduled**

Owner olarak logo renk ve gönderici kimliği ayarlamak istiyorum; böylece alıcılarda kurumsal güven oluşturmak.

Bağımlılıklar: F05, N01 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Logo güvenli yüklenir

- [ ] Contrast korunur

- [ ] Custom sender domain doğrulanmadan kullanılmaz

**Technical tasks**

- Brand settings/asset pipeline

- Preview UI

- Domain verification ve accessibility

Test trace: Story-specific acceptance criteria



### V06 — Public integration API ve webhooks

**Growth · V2 · P1 · 8 SP · 40 h · Unscheduled**

Admin olarak yetkili sistemleri DocRelay'e bağlamak istiyorum; böylece iş akışlarını otomatikleştirmek.

Bağımlılıklar: F03, F04, G01 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Scoped key rotate/revoke çalışır

- [ ] Outbound webhook signed ve retry idempotent

- [ ] SSRF önlemi test edilir

**Technical tasks**

- API credential model ve rate limits

- webhook subscriptions/worker

- Developer docs ve security tests

Test trace: Story-specific acceptance criteria



### V07 — Advanced analytics

**Growth · V2 · P1 · 5 SP · 24 h · Unscheduled**

Owner olarak gecikme ve takip maliyetini ölçmek istiyorum; böylece süreçleri iyileştirmek.

Bağımlılıklar: H01, N03 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Metric denominator tanımlı

- [ ] Manual follow-up ve first-pass acceptance ölçülür

- [ ] PII dışarı çıkmaz

**Technical tasks**

- Aggregate projection ve period queries

- Charts/export UI

- Metric consistency tests

Test trace: Story-specific acceptance criteria



### V08 — OCR ve AI precheck

**Growth · V3 · P2 · 8 SP · 40 h · Unscheduled**

Reviewer olarak olası yanlış belgeyi erken görmek istiyorum; böylece inceleme zamanını azaltmak.

Bağımlılıklar: D03, R03, G04 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] AI yalnız öneri verir

- [ ] Provider ve veri transferi onaylı

- [ ] False positive/negative ölçülür

- [ ] İnsan kararı korunur

**Technical tasks**

- Evaluation dataset ve provider privacy ADR

- Precheck async pipeline

- Review hint ve quality tests

Test trace: Story-specific acceptance criteria



### V09 — WhatsApp/SMS

**Growth · V3 · P2 · 8 SP · 32 h · Unscheduled**

Admin olarak uygun kanaldan hatırlatma göndermek istiyorum; böylece erişim oranını artırmak.

Bağımlılıklar: N03, G04 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Consent ve kanal kuralları doğrulanır

- [ ] Opt-out işlenir

- [ ] Sadece güvenli link gönderilir

**Technical tasks**

- Provider feasibility ve channel adapters

- Preferences UI

- Delivery/opt-out tests

Test trace: Story-specific acceptance criteria



### V10 — Expiry ve renewal

**Growth · V3 · P2 · 8 SP · 32 h · Unscheduled**

Admin olarak süreli belgenin yenilenmesini istemek istiyorum; böylece uygunluk sürelerini takip etmek.

Bağımlılıklar: V01, R03 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Expiry tarihi doğrulanır

- [ ] Tek renewal occurrence açılır

- [ ] Eski sürüm retention politikasına bağlı

**Technical tasks**

- Expiry metadata ve renewal worker

- Expiry dashboard

- Timezone ve duplicate tests

Test trace: Story-specific acceptance criteria



### V11 — SSO, SCIM ve white-label

**Growth · V3 · P2 · 13 SP · 60 h · Unscheduled**

Enterprise Owner olarak kurumsal kimlik ve marka ayarlarını yönetmek istiyorum; böylece merkezi IT ile uyumlu çalışmak.

Bağımlılıklar: V05, I04, W04 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] IdP issuer/audience doğrulanır

- [ ] Deprovision erişimi kaldırır

- [ ] Custom domain TLS ve tenant routing güvenli

**Technical tasks**

- OIDC/SAML/SCIM feasibility

- Domain routing ve onboarding

- Tenant confusion/security tests

- Uygulama öncesi ayrı story'lere böl

Test trace: Story-specific acceptance criteria



### V12 — Multi-region data residency

**Growth · V3 · P2 · 13 SP · 60 h · Unscheduled**

Enterprise Owner olarak uygun veri bölgesini seçmek istiyorum; böylece sözleşme ve residency ihtiyaçlarını karşılamak.

Bağımlılıklar: G04, G02 | PRD: — | UX: —

API: Internal / future contract

**Acceptance criteria**

- [ ] Region policy tüm data/backup/worker akışını kapsar

- [ ] Cross-region erişim ve transfer denetimli

- [ ] Migration/rollback proof

**Technical tasks**

- Residency ADR ve data plane routing

- Region-aware deployment POC

- Region isolation testleri

- Uygulama öncesi ayrı story'lere böl

Test trace: Story-specific acceptance criteria



## Validation

179/179 API operasyonu, 33/33 ekran, 45/45 FR, 10/10 NFR ve 40/40 referans test senaryosu eşleşti. Bağımlılıklar DAG olarak kontrol edildi; sprintte önkoşul sırası korunur. Bu kontroller statik; testler çalıştırılmadı, plan müşteri/ekip tarafından onaylanmadı.

GitHub/Jira kayıtları canlı oluşturulmadı. CSV external parent mapping hedef Jira import sihirbazında önce deneme projesinde doğrulanmalı; GitHub JSONL bir payload kataloğu, otomatik gönderim değildir.