# DocRelay — Database Design & ER Diagram v0.1
15 Kasım 2026 | Draft | PRD v0.1 / SAD v0.1 / UX v0.1

**63 tablo · 626 alan · 33 enum · 13 şema · 15 ER diyagramı**

Bu belge öneri niteliğindedir. PostgreSQL runtime veya .NET SDK ile doğrulanmamıştır. SQL ve EF skeleton referans paketinde; canlı migration değildir.

## 01 — Tasarım kararları

**Temel yaklaşım:** PostgreSQL 16+ uyumlu referans model, EF Core 10/Npgsql 10, shared database + schema per module. Bir kullanıcı global kimliktir; Workspace Membership tenant rolünü taşır. Her Collection tek alıcıya aittir. Belge/field tipleri sektör bağımsızdır. Dosya blob’ları DB’ye değil private object storage’a yazılır.

**Model sınırı:** 12 domain modülü + messaging teknik şeması. 63 tablo: 59 özel persistence tablosu ve IdentityUserContext tarafından yönetilen 4 framework tablosu. 51 RLS kapsamlı tablo (50 tenant satırı tablosu + workspace registry). 33 enum sözlüğü. Fiziksel DDL taslağı framework tablolarını yaratmaz.

**Ortak tipler:** UUIDv7 uygulamada; UTC DateTimeOffset (offset sıfır) → timestamptz; DateOnly → date; TimeOnly → time; long → bigint (byte/para minor units); JSONB typed versiyonlu config; enum string kodu + CHECK. UUID ve zaman DB default’ları ile uygulama davranışı tutarlı olmalı.

**Aggregate ownership:** Collections, Requirement, Submission ve Review kendi modülünde; file metadata Documents’a aittir. E-posta ve dosya içeriği event/audit payload’ına yazılmaz. Cross-module ID referansları varsayılan contract doğrulaması; aynı schema composite FK ve tüm tenant tabloları için workspace registry FK fiziksel. Silme RESTRICT; kontrollü purge. Domain nesnesi ile persistence Row aynı olmak zorunda değil.

**Kimlik ve yetki:** IdentityUserContext<ApplicationUser, Guid> kullanımı önerildi; global ASP.NET Identity rol tabloları yerine membership rolü ve platform_admins. Kullanıcı aynı veya birden çok workspace’e üye olabilir. Owner devri atomik; son aktif owner kaldırılamaz. Member resource/assignment kontrolü; Viewer download ayrı izin. Admin metadata erişimi default, içerik yok.


## 02 — Tenant izolasyonu ve erişim

**RLS:** Tenant tablolarında workspace_id NOT NULL; UNIQUE(workspace_id,id); intra-module child FK(workspace_id,parent_id). Registry id=scope. ENABLE + FORCE RLS; non-owner runtime role, no BYPASSRLS/SUPERUSER/DDL/TRUNCATE. EF filter ikinci erişim yardımcısı değil, RLS ile defense-in-depth. SQL injection veya ele geçirilmiş runtime credential karşısında custom GUC tek başına güvenlik sınırı değildir.

**Scoped transaction:** API membership veya recipient/session grant doğrular, yetkili WorkspaceId’yi üretir. Transaction aç, aynı bağlantıda SELECT set_config('app.workspace_id', verifiedId, true), query/command çalıştır, commit/rollback. Read dahil scope gerekli. Route/host selector yetki değildir; connection pooling ve retry test edilir.

**Bootstrap:** Login + workspace discovery dar kapsamlı kontrol düzlemi servisi/rolü ile yapılır; kullanıcı kendi üyeliklerinin minimal listesine erişir. Workspace oluşturma yetkisi onaylı registration işlemi altında yeni UUID ile scoped transaction. Link/OTP davet formatı workspace UUID selector + opaque secret; selector yetki değildir, HMAC ve policy eşleşmesi zorunlu. Raw tokens, OTP, signed URL saklanmaz/loglanmaz; teslim için şifreli kısa ömürlü payload ve key version.

**Global scheduler:** dispatch_queue sadece workspace_hint_id, job ID, lane, lease, retry metadata taşır. Ayrı scheduler rolü ile claim; global payload okuma yok, ardından scoped worker transaction. Global identity/billing catalog/webhook/admin kayıtları ayrıca kısıtlanır. Uygulama genel SELECT/DELETE/UPDATE GRANT almaz; production grant matrix ayrı güvenlik incelemesi.

**RLS negatif testleri:** Scope yoksa boş sonuç; A scope’unda B satırı select/update/delete olmaz, insert hataya düşer; FK başka tenant parent kabul etmez. Aynı pooled connection A→B→no scope; admin ve worker negatif senaryoları. REVOKE/expire link sonrası açılmış oturum ve yeni signed URL reddedilir.


## 03 — Collection ve template yaşam döngüsü

**Snapshot:** TemplateVersion ve TemplateField yayınlandıktan sonra immutable. Collection draft oluşturulduğunda seçilen snapshot materialize edilir; requirement field_key, label, config ve config_version bağımsız saklanır. Contact adı/e-posta/dil snapshot’ı gönderim anında kesinleşir; iletişim değişikliği aktif talebi sessizce değiştirmez.

**Aktivasyon:** Collection Draft→Active: valid contact, zorunlu item, quota ve access policy. Workspace/collection/usage hesabı kilit sırası sabit; slot, link, reminder snapshot, domain transition ve outbox aynı PostgreSQL transaction’ında (shared connection/transaction). Batch item başına ayrı transaction ve idempotency; kısmi başarısızlık raporlanır.

**Review ve concurrency:** Requirement current_submission_id yalnızca kendi attempt’ine composite FK ile bağlanır. Attempt finalized payload immutable; durum değişebilir. Review submission başına bir karar; rejected reason zorunlu; review expected Version ile yarış engellenir. Son scan event eski attempt’e aitse current state değişmez. File attempt N clean file; hepsi temiz değilse review yok.

**Tamamlama:** Required her item Accepted veya gerekçeli NotApplicable ise Completed. Yetkili override ancak requirement bazında gerekçe + audit; optional açık kalabilir. Accepted/applicable-required progress; all-N/A North Star hariç. Complete/cancel slot release exactly once, reminder stop, access policy uygulanır. Reopen slot reacquire + link_epoch increment; archive terminal state snapshot. Overdue persist edilmez (Active ∧ due_at geçmiş ∧ iş bekliyor).

**Dinamik alanlar:** File: {"schemaVersion":1,"maxFiles":10,"maxBytes":25000000,"allowedMime":["application/pdf"]}; text: {"minLength":1,"maxLength":200}; number: min/max/scale; date: min/max ISO; choice: stable value/label array. Server versioned validation; scalar value_json JSON scalar tipine göre (date ISO string); file value NULL; required, max size ve typed validation app transaction içinde. Pilotta limitler kesinleşecek.


## 04 — File pipeline, access ve retention

**Upload/finalize:** Recipient link → OTP policy → scoped cookie. Init slot + size/hash reservation, random staging key, kısa signed upload. Finalize HEAD/version/size/hash doğrular; exact staging version DB’ye kaydedilir; tekrar finalize aynı result veya conflict. S3-compatible provider version pinning desteklemiyorsa mediated upload gateway; staging signer yalnız yazma, clean signer yalnız authorized read.

**Scan/promotion:** Scan worker exact pinned version stream eder, declared MIME değil imza/format doğrular. Sonuç temizse immutable clean key/version + checksum; malware/invalid karantinaya, scanner hatası retry/dead; fail closed. Job/promotion idempotent; crash orphan sweeper. Scan status ve review status ayrı. Download her seferinde tenant/resource/grant testinden sonra kısa link; strict revocation gerekirse proxy.

**Retention:** Retention policy terminal collection retention_due_at ile snapshot; aktif dosya ve prior attempt policy uyumlu. Legal hold delete öncesi tekrar kontrol; erase request ayrı onaylı işlem. Deletion tasks exact version + zone ile retry; storage byte release fiziksel silme doğrulandıktan sonra. Referanslar ve snapshot PII anonymization/purge, audit minimal metadata. Backup restore öncesi deletion ledger replay tasarımı gerekir; bu tablolardaki deletion task/denetim kayıtları bağımsız korunan ledger’a aktarılmalı.

**Export:** Job frozen manifest of approved clean file IDs + exact clean version, authorized at request and download; no arbitrary path. Stream ZIP, bounded sizes, sanitized safe_path, artifact checksum/expiry. Deleted/revoked membership or legal deletion invalidates artifact. Unapproved content export only explicit policy.


## 05 — Billing, quota ve async işlem

**Billing:** Plans → PlanVersions → Prices → Subscriptions → Entitlements. TRY (TR) / USD (global) by verified invoice country; immutable price/plan version; no card data. Starter 399 TL/$19, Professional 999 TL/$49, Business 2.490 TL/$99 per month hypothesis; minor units 39900/1900,99900/4900,249000/9900. GB decimal önerisi: 5/25/100×10^9 bytes; pricing/limit pilot kararı.

**Quota:** UsageAccount dimension active_collections/seats/storage_bytes; reserve under row lock, compare committed+reserved+quantity to limit, then reserve + ledger same transaction. Commit converts reserved→committed; release exactly once by operation key, no negative counters. Plan downgrade/grace blocks new starts but bounded existing recipient upload policy; archived content no silent erase. Account/subscription ordering and reconciliation job; price overlap serialized under plan version lock.

**Reminder & notifications:** Reminder rules snapshot on activation and timezone-aware UTC occurrence; unique collection_policy + generation + rule_key. On re-open/deadline edit advance generation and cancel stale schedules. Before send recheck collection/current requirement statuses; only Pending/Rejected/Quarantined expected recipient action. Provider delivery attempts + redacted error; dedup provider where supported; unknown send outcome reconcile rather than assume exactly-once.

**Outbox/Inbox:** Domain mutation + outbox row + job/queue pointer atomically. Consumer transaction + unique(workspace_id,consumer,message_id). Lease claim SELECT FOR UPDATE SKIP LOCKED, update token/expiry; completion with matching lease_token. At-least-once, stale worker fencing, bounded backoff+jitter, dead-letter retry by authorized ops. Webhook verified signature/timestamp, unique(provider,event_id), authoritative provider state reconciled. No tokens or documents in event payload.

**Reporting:** Initially indexed authoritative read queries; optional rebuildable collection_projection/daily_metrics as source-version projections. Never use projections for auth, quota or transition invariants. Cursor pagination (updated_at,id); target indexes per workspace/status, assignee, contact, due, scan, schedule.


## 06 — EF Core, rollout ve doğrulama

**Mapping:** Her modül kendi DbContext + migration history table; domain classes/internal entities, persistence row mapping, explicit type mapping. Common.cs BaseEntity/TenantEntity/IVersionedEntity, generated EF configs and typed enums provided. C# row skeletons factories/behavior/repositories içermez; Version artırımı mutation’da zorunlu; IsConcurrencyToken tek başına artırmaz. JSONB JsonDocument (polymorphic typed schema validator) veya stable complex property ToJson.

**Migration:** SQL referansı empty DB için, production’da EF migrations authoritative. SQL ve equivalent EF migration aynı DB’ye uygulanmaz. Framework migration önce; registry sonra; schema tables sonra circular/same-schema FK constraints + RLS + role grants. Cross-module FK yerine contract check; registry FK explicitly migration. Review EF generated SQL (including enum CHECK, RLS, FK cycles, registry FK), expand/backfill/contract, PITR before destructive migration.

**Acceptance matrix:** DB-01 RLS A→B/no scope; DB-02 cross-tenant FK; DB-03 stale review conflict; DB-04 duplicate finalize and late scan; DB-05 quota race/release; DB-06 duplicate batch/outbox/webhook; DB-07 publish snapshot unchanged; DB-08 link revocation/OTP atomic attempt; DB-09 privacy legal hold/delete/restore; DB-10 export revoke and exact version; DB-11 reminder suppression; DB-12 projection replay and stale version.

**Açık kararlar:** PostgreSQL major/patch, data region/provider, OTP/link TTL, retention and backup duration, all-N/A/optional completion UI, contact dedup policy (C01 ile karara bağlandı: aktif e-posta tekilliği), price/GB/downgrade rules, seats and invitation policy, recurrence (P1), global provider invoice model, control-plane role grant matrix and PII encryption policy. Figma örnek verileri değil PRD/SAD iş kuralları canonical.

**Doğrulama sınırı:** Model/DDL/diagram/EF skeleton aynı metadata’dan üretildi. Statik referans ve key kontrolleri yapılacak; bu ortamda PostgreSQL sunucusu ve .NET SDK yok. SQL/EF henüz çalıştırılmamış ve derlenmemiştir; production migration, grant matrix, load/security tests ve yasal inceleme açık.


## 07 — Şema envanteri

| Şema | Tablo sayısı |
|---|---:|
| identity | 6 |
| workspace | 6 |
| contacts | 5 |
| templates | 3 |
| collections | 8 |
| access | 3 |
| documents | 4 |
| automation | 6 |
| billing | 10 |
| exports | 3 |
| audit | 2 |
| reporting | 2 |
| messaging | 5 |

![Schema overview](erd/00_schema_overview.svg)

![Core ERD](erd/01_core_collection.svg)

ERD legend: solid = physical FK (Identity framework-managed); dashed = contract refs. Crow end = many-capable, unique constraints narrow the actual cardinality. Registry FK implicit. Full DOT/SVG/PNG in ZIP.

## 08 — Tam veri sözlüğü

`T` tenant, `R` registry, `G` restricted global, `Q` scheduler, `I` framework. ? nullable; = SQL default. @enum maps varchar(48) + check. Cross-schema refs (except registry) are contracts. Identity I fields follow framework migrations.

### identity


#### `identity.users` — I

ASP.NET Core Identity global hesap; email login, tenant rolü yok

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | PK IdentityUser<Guid> |
| `user_name` | `varchar(256)` | Email tabanlı login |
| `normalized_user_name` | `varchar(256)` | Unique Identity login |
| `email` | `varchar(256)` | E-posta |
| `normalized_email` | `varchar(256)` | Unique login politikası |
| `email_confirmed` | `boolean` | Doğrulama |
| `password_hash` | `text?` | Identity hash |
| `security_stamp` | `text?` | Oturum iptali |
| `concurrency_stamp` | `text?` | Identity optimistic token |
| `phone_number` | `text?` | Opsiyonel |
| `phone_number_confirmed` | `boolean` | Doğrulama |
| `two_factor_enabled` | `boolean` | MFA |
| `lockout_end` | `timestamptz?` | Kilit bitişi |
| `lockout_enabled` | `boolean` | Kilit özelliği |
| `access_failed_count` | `integer` | Başarısız deneme |
| `display_name` | `varchar(160)?` | Görünen ad; bekleyen (doğrulanmamış) hesapta NULL, etkinleştirmede belirlenir (ADR-015 A2) |
| `locale` | `varchar(10)` | tr/en |
| `time_zone` | `varchar(80)` | IANA |
| `created_at` | `timestamptz` | UTC |

**Rule:** EF Identity migration tek kaynak; framework alan nullability/default ayarları EF modelinde doğrulanır. ADR-015 A2 (e-posta-önce etkinleştirme): `ck_users_activation_state` — bekleyen hesapta `password_hash` ve `display_name` NULL, onaylı hesapta ikisi de dolu; `users_activation_guard` (BEFORE UPDATE) yalnız tek ilk etkinleştirmeye (bekleyen → onaylı, parola + ad + yeni damgalar) izin verir; `email_confirmed` varsayılanı false.

#### `identity.user_claims` — I

Global claim; tenant permission değil

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `integer` | PK identity-generated |
| `user_id` | `uuid` | FK users |
| `claim_type` | `text?` | Tip |
| `claim_value` | `text?` | Değer |

**References:** `user_id>identity.users.id`

#### `identity.user_logins` — I

Harici login; launch opsiyonel

| Column | Type / NULL / default | Description |
|---|---|---|
| `login_provider` | `varchar(128)` | PK parçası |
| `provider_key` | `varchar(128)` | PK parçası |
| `provider_display_name` | `text?` | Ad |
| `user_id` | `uuid` | FK users |

**References:** `user_id>identity.users.id`

#### `identity.user_tokens` — I

Identity framework token/MFA

| Column | Type / NULL / default | Description |
|---|---|---|
| `user_id` | `uuid` | PK parçası |
| `login_provider` | `varchar(128)` | PK parçası |
| `name` | `varchar(128)` | PK parçası |
| `value` | `text?` | Framework token; hassas değer koruması |

**References:** `user_id>identity.users.id`

#### `identity.consent_records` — G

Hesap tamamlamada verilen şart kabulü ve isteğe bağlı pazarlama onayının değiştirilemez kanıtı (ADR-015 Amendment A5)

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | PK, UUIDv7 (CHECK) |
| `user_id` | `uuid` | FK `identity.users`, ON DELETE RESTRICT |
| `document` | `varchar(48)` | `terms` / `marketing` (CHECK) |
| `version` | `varchar(40)` | Sunucunun karşılaştırdığı yayımlanmış sürüm; biçim CHECK |
| `decision` | `varchar(48)` | terms → `accepted`; marketing → `granted` / `withdrawn` (CHECK) |
| `locale` | `varchar(10)` | `tr` / `en`; sayfanın gösterildiği dil (istemcinin beyanı) |
| `recorded_at` | `timestamptz` = `clock_timestamp()` | Sunucu zamanı; uygulama yazamaz |

**References:** `user_id>identity.users.id`

**Rule:** Yalnız ekleme: `docrelay_control` altı sütunu INSERT edebilir (`recorded_at` hariç); SELECT, UPDATE, DELETE yok; başka uygulama rolü yok. RLS yok (global Identity tablosu). Satırlar etkinleştirme işleminde, etkinleştirmeyle birlikte yazılır. Saklama süresi ve hukuki dayanak yasal incelemeye bağlıdır.

#### `identity.request_quotas` — G

Anonim Identity işlemlerinin (kayıt, doğrulama, yeniden gönderme) replikalar arası paylaşılan istemci başına kota pencereleri (ADR-015 Amendment A6, I01-T03)

| Column | Type / NULL / default | Description |
|---|---|---|
| `operation` | `varchar(32)` | PK parçası; `register` / `verify_email` / `resend_verification` (CHECK) |
| `partition_hash` | `bytea` | PK parçası; istemci bölümünün anahtarlı HMAC-SHA256 özeti (32 bayt, CHECK); adres saklanmaz |
| `window_ends_at` | `timestamptz` | Sabit pencerenin bitişi (veritabanı saati) |
| `permits_used` | `int` | Penceredeki istek sayısı; limit + 1'de doyar (CHECK 1–1000001) |

**Rule:** `docrelay_control` dört sütunda SELECT/INSERT, iki sütunda UPDATE ve tablo düzeyinde DELETE (süresi dolmuş satırların sınırlı temizliği); başka uygulama rolü yok. RLS yok (kiracı veya hesap verisi yok). Satır, istek başına en çok 8 süresi dolmuş başka satırı silen fırsatçı temizlikle kaldırılır: fiziksel saklama süresi pencereyle sınırlı değildir (sonraki kota isteği gelene kadar kalabilir). Özetler takma adlıdır (anonim değildir); üretim saklama gereksinimleri ve yasal inceleme açıktır.

#### `identity.sessions` — G

Business session store (I02, ADR-015 Amendment A8.1): the browser holds a random 256-bit handle (Data Protection–protected in
`__Host-dr-business`); this table holds only its SHA-256 and database-clock times. No ticket, claims or personal data.
Platform sessions (H03) are not stored here yet.

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `user_id` | `uuid` | Global user referansı (FK, ON DELETE RESTRICT) |
| `audience` | `varchar(16)` | `business` |
| `secret_hash` | `bytea` | SHA-256 of the handle (keyless hash of a 256-bit random value) |
| `security_stamp_hash` | `bytea` | SHA-256 of the account security stamp at sign-in; a stamp change invalidates every session |
| `persistent` | `bool` | Remember-me: persistent cookie only, never longer lifetimes |
| `created_at` | `timestamptz=clock_timestamp()` | Oluşturma zamanı (UTC) |
| `last_seen_at` | `timestamptz` | Son aktivite (idle expiry, 30 min; refreshed at most once a minute) |
| `expires_at` | `timestamptz` | Absolute expiry (8 h) |
| `revoked_at` | `timestamptz?` | İptal (rotation at sign-in, sign-out) |

**Constraints:** `UNIQUE(secret_hash)`; `CHECK (audience = 'business')`; 32-byte hashes; `last_seen_at <= expires_at AND created_at < expires_at`

**Indexes:** `user_id,expires_at`

**References:** `user_id>identity.users.id`

**Access:** `docrelay_control` SELECT all, INSERT (no `created_at`, `revoked_at`), UPDATE (`last_seen_at`, `revoked_at`); no DELETE,
no RLS (global Identity table, column grants), no other role. Retention/purge is a production requirement (ADR-015 A8).

#### `identity.platform_admins` — G

Ayrı admin yetki ataması

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `user_id` | `uuid` | Global identity |
| `role_code` | `varchar(40)` | ops/security/billing |
| `revoked_at` | `timestamptz?` | İptal |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

**Constraints:** `UNIQUE(user_id,role_code)`

**References:** `user_id>identity.users.id`

### workspace


#### `workspace.workspaces` — R

Tenant registry; id tenant sınırı

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `name` | `varchar(160)` | İşletme adı |
| `slug` | `varchar(100)` | Global merkezî benzersiz slug |
| `status` | `@workspace_status='active'` | Yaşam döngüsü |
| `locale` | `varchar(10)` | Varsayılan dil |
| `time_zone` | `varchar(80)` | IANA timezone |
| `billing_country` | `char(2)` | ISO 3166-1 alpha-2 |
| `country_verified_at` | `timestamptz?` | Fatura ülke doğrulaması |
| `currency` | `char(3)` | ISO 4217 |
| `region_code` | `varchar(30)` | Veri yerleşim profili |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | Son değişiklik |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

**Constraints:** `UNIQUE(slug)`; `CHECK (version > 0)`

**Rule:** Registry bootstrap ve discovery restricted control plane; normal tenant erişimi id=scope. W01 (ADR-015 §3, A9.2): `docrelay_control` yalnız aktif üyeliği olduğu çalışma alanlarının `id, name, slug, status, locale` sütunlarını görür (`workspace_member_directory`); runtime rolü yalnız oluşturma sütunlarını INSERT edebilir (`country_verified_at`, `version` ve zaman damgaları hariç, A9 R6); UPDATE W02'dedir. Slug: ad önekinin ASCII katlaması + tam 128-bit kimliğin Crockford base32 kodu (A9.3); `region_code` D-01 kararına dek `unassigned`.

#### `workspace.memberships` — T

Workspace içi tek rol/üyelik

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `user_id` | `uuid` | Global kullanıcı |
| `role` | `@membership_role` | Tenant rolü |
| `status` | `@membership_status='active'` | Üyelik durumu |
| `can_download` | `boolean=false` | Viewer dahil ek izin |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | Son değişiklik |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,user_id)`

**Indexes:** `workspace_id,role,status`

**References:** `user_id>identity.users.id`

**Rule:** En az bir aktif owner; transfer workspace row lock altında. W01 (ADR-015 §3): `tenant_scope TO docrelay_app`; `membership_self` (SELECT, `docrelay_control`, `user_id = app.user_id`) yalnız `workspace_id, user_id, role, status` sütunlarını açar. İlk owner üyeliği yalnız bootstrap kullanım senaryosunda yazılır (A9.4).

#### `workspace.creation_requests` — C

Çalışma alanı oluşturma rezervasyonu (ADR-015 §3/§5, W01); kontrol düzlemi, tenant satırı değildir

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `user_id` | `uuid` | Doğrulanmış oturum öznesi (FK identity.users, RESTRICT) |
| `idempotency_key` | `varchar(120)` | İstemcinin anahtarı (16–120) |
| `request_hash` | `bytea` | Kanonik istek parmak izi (SHA-256, 32 bayt) |
| `created_workspace_id` | `uuid` | Sunucunun ayırdığı UUIDv7; registry FK yok (çalışma alanından önce var) |
| `status` | `varchar(16)='pending'` | pending / completed / failed (W01 failed yazmaz) |
| `status_code` | `smallint?` | completed için 201 |
| `lease_token` | `uuid?` | Kiralama çiti (pending iken zorunlu) |
| `lease_until` | `timestamptz?` | Kiralama sonu (120 sn) |
| `expires_at` | `timestamptz` | Yeniden oynatma penceresi sonu (24 sa) |
| `completed_at` | `timestamptz?` | Tamamlanma zamanı |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC); kullanıcı başına günlük sınır |

**Constraints:** `UNIQUE(user_id, idempotency_key)`; `UNIQUE(created_workspace_id)`; `CHECK (status IN ('pending','completed','failed'))`; durum/kiralama/uzunluk tutarlılık CHECK'leri

**Indexes:** `user_id,created_at`

**References:** `user_id>identity.users.id`

**Rule:** ENABLE + FORCE RLS; yalnız `docrelay_control`: `creation_request_self_select/insert/update` (`user_id = app.user_id`; INSERT yalnız `pending`); INSERT/UPDATE sütun yetkileri ADR-015 §3; DELETE yok; runtime ve mailer erişemez. Kilit sırası: kullanıcı başına advisory lock, sonra satır (A9.3).

#### `workspace.invitations` — T

Üye daveti

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `email_normalized` | `varchar(256)` | Hedef |
| `role` | `@membership_role` | Verilecek rol |
| `status` | `@invitation_status='pending'` | Durum |
| `secret_hash` | `bytea` | HMAC; plaintext yok |
| `key_version` | `smallint` | HMAC anahtar sürümü |
| `expires_at` | `timestamptz` | Expiry |
| `inviter_membership_id` | `uuid` | Davet eden |
| `accepted_at` | `timestamptz?` | Kabul |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(secret_hash)`

**Indexes:** `workspace_id,email_normalized WHERE status = 'pending'`

**References:** `inviter_membership_id>workspace.memberships.id`

#### `workspace.settings` — T

Güvenlik ve varsayılan locale/retention

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `default_access_policy` | `@access_policy='link_only'` | Varsayılan alıcı erişimi |
| `owner_mfa_required` | `boolean=false` | Org policy |
| `retention_days` | `integer?` | Onaylı saklama politikası; NULL = yapılandırılmadı (D-03 açık; ADR-015 A9.2) |
| `link_ttl_hours` | `integer?` | Link geçerliliği; NULL = yapılandırılmadı (D-03 açık; ADR-015 A9.2) |
| `locale` | `varchar(10)` | Varsayılan dil |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | UTC |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id)`; `CHECK (retention_days IS NULL OR retention_days > 0)`; `CHECK (link_ttl_hours IS NULL OR link_ttl_hours > 0)`

**Rule:** W01 varsayılanları oluşturur (`link_only`, MFA zorunlu değil, çalışma alanı dili; saklama ve link süresi NULL). Bu değerlere ihtiyaç duyan her sonraki işlem NULL iken reddetmelidir (fail closed). Düzenleme W02'dedir.

#### `workspace.privacy_requests` — T

KVKK/GDPR data request metadata

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `kind` | `@privacy_kind` | Talep türü |
| `status` | `@privacy_status` | Durum |
| `subject_contact_id` | `uuid?` | Data subject contact |
| `subject_user_id` | `uuid?` | Data subject user |
| `requested_by_membership_id` | `uuid` | Yetkili başlatan |
| `reason_code` | `varchar(80)` | Gerekçe kodu |
| `approved_at` | `timestamptz?` | Onay |
| `completed_at` | `timestamptz?` | Sonuç |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `CHECK (num_nonnulls(subject_contact_id,subject_user_id)=1)`

**Indexes:** `workspace_id,status,created_at`

**References:** `subject_contact_id>contacts.contacts.id`; `subject_user_id>identity.users.id`; `requested_by_membership_id>workspace.memberships.id`

#### `workspace.legal_holds` — T

Saklama/silme engeli

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_id` | `uuid` | Kapsam |
| `reason_code` | `varchar(80)` | Hukuki gerekçe kodu |
| `placed_by_membership_id` | `uuid` | Yetkili |
| `released_at` | `timestamptz?` | Kaldırılma |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Indexes:** `workspace_id,collection_id WHERE released_at IS NULL`

**References:** `collection_id>collections.collections.id`; `placed_by_membership_id>workspace.memberships.id`

### contacts


#### `contacts.contacts` — T

Bireysel/kurumsal alıcı

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `type` | `@contact_type` | Kişi/kurum |
| `display_name` | `varchar(200)` | Ad veya unvan |
| `email` | `varchar(256)` | Erişim adresi |
| `email_normalized` | `varchar(256)` | Mükerrer anahtarı: kırpılmış e-postanın ASCII küçük harfi (`lower(email COLLATE "C")`, C01 D01) |
| `locale` | `varchar(10)` | Alıcı dili |
| `external_ref` | `varchar(120)?` | Kaynak sistem referansı |
| `search_key` | `varchar(480)` | Ad arama anahtarı: `display_name` için S2 katlaması (NFD, işaretler atılır, ı→i, invariant küçük harf); yalnızca ContactStore yazar, hiçbir yanıtta yer almaz (C01 D07) |
| `archived_at` | `timestamptz?` | Arşiv |
| `version` | `bigint` | Concurrency; uygulama yazar (1'den başlar) |
| `updated_at` | `timestamptz` | UTC; veritabanı saati, uygulama yazar |
| `created_at` | `timestamptz` | Oluşturma zamanı (UTC); veritabanı saati, uygulama yazar; değişmez |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id ON DELETE RESTRICT; RLS ENABLE + FORCE (`tenant_scope`); `docrelay_app`: SELECT, INSERT ve `id`, `workspace_id`, `created_at` dışındaki sütunlarda UPDATE; DELETE yok (C01).

**Constraints:** `type IN ('person','organization')`; `locale IN ('tr','en')`; `version>0`; UUIDv7 id; yalnızca yazdırılabilir ASCII e-posta; `email_normalized = lower(email COLLATE "C")`.

**Indexes:** `workspace_id,email_normalized`; `workspace_id,updated_at DESC,id DESC`; `UNIQUE(workspace_id,email_normalized) WHERE archived_at IS NULL` (`uq_contacts_contacts_active_email`)

**Rule:** Bir workspace içinde aktif contact'lar arasında normalize e-posta tekildir (tür fark etmez); arşivlenmiş contact'lar yeniden kullanımı engellemez; aynı e-posta farklı workspace'lerde serbesttir; otomatik birleştirme yoktur. Yalnızca `uq_contacts_contacts_active_email` üzerindeki 23505, `DUPLICATE_CONTACT` olur (C01 D02–D04, owner 2026-12-10; önceki "hard uniqueness yok" kuralının yerine geçer).

#### `contacts.contact_groups` — T

Alıcı grupları

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `name` | `varchar(120)` | Grup adı |
| `archived_at` | `timestamptz?` | Arşiv |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,name)`

#### `contacts.group_members` — T

ContactGroup M:N

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `group_id` | `uuid` | Grup |
| `contact_id` | `uuid` | Alıcı |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,group_id,contact_id)`

**Indexes:** `workspace_id,contact_id`

**References:** `group_id>contacts.contact_groups.id`; `contact_id>contacts.contacts.id`

#### `contacts.import_jobs` — T

CSV import preview, mapping, result

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `requested_by_membership_id` | `uuid` | Operatör |
| `status` | `@import_status` | İş durumu |
| `source_file_id` | `uuid?` | Taranmış geçici CSV |
| `column_mapping` | `jsonb='{}'::jsonb` | Sütun eşleme |
| `total_rows` | `integer=0` | Toplam |
| `successful_rows` | `integer=0` | Başarılı |
| `failed_rows` | `integer=0` | Hatalı |
| `expires_at` | `timestamptz` | Geçici saklama |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `CHECK (total_rows >= 0 AND successful_rows >= 0 AND failed_rows >= 0 AND successful_rows+failed_rows<=total_rows)`

**Indexes:** `workspace_id,status,created_at`

**References:** `requested_by_membership_id>workspace.memberships.id`; `source_file_id>documents.file_objects.id`

#### `contacts.import_rows` — T

Satır bazlı doğrulama; raw CSV yok

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `import_job_id` | `uuid` | Import |
| `row_number` | `integer` | CSV satırı |
| `contact_id` | `uuid?` | Başarılı alıcı |
| `error_codes` | `jsonb='[]'::jsonb` | Güvenli hata kodları |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,import_job_id,row_number)`; `CHECK (row_number > 0)`

**References:** `import_job_id>contacts.import_jobs.id`; `contact_id>contacts.contacts.id`

### templates


#### `templates.templates` — T

Template aggregate root

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `name` | `varchar(160)` | Şablon adı |
| `status` | `@template_status` | Durum |
| `current_published_version_id` | `uuid?` | Son published sürüm |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | UTC |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Indexes:** `workspace_id,status,updated_at DESC,id DESC`

**References:** `current_published_version_id>templates.template_versions.id`

#### `templates.template_versions` — T

Published immutable snapshot

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `template_id` | `uuid` | Kök şablon |
| `revision` | `integer` | Şablon sürümü |
| `status` | `@template_status` | Draft/published/archived |
| `name` | `varchar(160)` | Snapshot adı |
| `description` | `text?` | Açıklama |
| `published_at` | `timestamptz?` | Yayın tarihi |
| `configuration_version` | `smallint=1` | JSON schema version |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,template_id,revision)`; `UNIQUE(workspace_id,template_id,id)`; `CHECK (revision > 0)`

**Indexes:** `workspace_id,template_id,status`

**References:** `template_id>templates.templates.id`

#### `templates.template_fields` — T

Typed configurable fields

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `template_version_id` | `uuid` | Sürüm |
| `field_key` | `varchar(80)` | Stable key |
| `label` | `varchar(160)` | Alıcı etiketi |
| `help_text` | `text?` | Açıklama |
| `type` | `@requirement_type` | Alan türü |
| `is_required` | `boolean=true` | Zorunlu |
| `position` | `integer` | Sıra |
| `config` | `jsonb='{}'::jsonb` | Typed validator config |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,template_version_id,field_key)`; `UNIQUE(workspace_id,template_version_id,position)`; `CHECK (position >= 0 AND jsonb_typeof(config)='object')`

**References:** `template_version_id>templates.template_versions.id`

### collections


#### `collections.batches` — T

Toplu oluşturma aggregate

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `name` | `varchar(180)` | Batch adı |
| `status` | `@batch_status` | Durum |
| `template_snapshot` | `jsonb` | Planlanan alanlar/policy snapshot |
| `requested_by_membership_id` | `uuid` | Başlatan |
| `idempotency_key` | `varchar(120)` | Retry anahtarı |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,idempotency_key)`

**Indexes:** `workspace_id,status,created_at`

**References:** `requested_by_membership_id>workspace.memberships.id`

#### `collections.collections` — T

Bir alıcı için belge/bilgi toplama aggregate

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `contact_id` | `uuid` | Alıcı ID |
| `batch_id` | `uuid?` | Toplu işlemin parentı |
| `template_version_id` | `uuid?` | Kaynak şablon sürümü |
| `assigned_membership_id` | `uuid?` | Sorumlu |
| `created_by_membership_id` | `uuid` | Oluşturan |
| `name` | `varchar(180)` | Talep başlığı |
| `message` | `text?` | Alıcı mesajı |
| `recipient_name` | `varchar(200)` | Gönderim snapshot |
| `recipient_email` | `varchar(256)` | Gönderim snapshot |
| `recipient_locale` | `varchar(10)` | tr/en |
| `status` | `@collection_status='draft'` | Durum |
| `archived_from_status` | `@collection_status?` | Arşiv öncesi terminal durum |
| `due_at` | `timestamptz?` | Son tarih UTC |
| `time_zone` | `varchar(80)` | IANA zone |
| `access_policy` | `@access_policy` | OTP politikası |
| `link_epoch` | `integer=0` | Grant invalidation |
| `activated_at` | `timestamptz?` | Aktivasyon |
| `completed_at` | `timestamptz?` | Son tamamlama |
| `cancelled_at` | `timestamptz?` | Son iptal |
| `archived_at` | `timestamptz?` | Arşiv |
| `retention_due_at` | `timestamptz?` | Saklama sonu |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | UTC |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `CHECK (link_epoch >= 0 AND version > 0)`; `CHECK ((status = 'archived' AND archived_from_status IS NOT NULL AND archived_from_status IN ('completed','cancelled') AND archived_at IS NOT NULL) OR (status <> 'archived' AND archived_from_status IS NULL AND archived_at IS NULL))`

**Indexes:** `workspace_id,status,due_at,id`; `workspace_id,assigned_membership_id,updated_at DESC,id DESC`; `workspace_id,contact_id,updated_at DESC,id DESC`; `workspace_id,batch_id`; `workspace_id,retention_due_at WHERE retention_due_at IS NOT NULL`

**References:** `contact_id>contacts.contacts.id`; `batch_id>collections.batches.id`; `template_version_id>templates.template_versions.id`; `assigned_membership_id>workspace.memberships.id`; `created_by_membership_id>workspace.memberships.id`

#### `collections.batch_items` — T

Alıcı bazlı batch sonuçları

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `batch_id` | `uuid` | Batch |
| `contact_id` | `uuid` | Alıcı |
| `collection_id` | `uuid?` | Başarılı collection |
| `status` | `@batch_item_status` | Sonuç |
| `error_code` | `varchar(80)?` | Güvenli hata kodu |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,batch_id,contact_id)`; `UNIQUE(workspace_id,collection_id)`

**References:** `batch_id>collections.batches.id`; `contact_id>contacts.contacts.id`; `collection_id>collections.collections.id`

#### `collections.requirements` — T

Collection child; bağımsız snapshot

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_id` | `uuid` | Collection |
| `field_key` | `varchar(80)` | Alan anahtarı |
| `label` | `varchar(160)` | Etiket |
| `help_text` | `text?` | Açıklama |
| `type` | `@requirement_type` | Alan türü |
| `is_required` | `boolean=true` | Zorunlu |
| `position` | `integer` | Sıralama |
| `config` | `jsonb='{}'::jsonb` | Typed field config |
| `config_version` | `smallint=1` | Config schema revision |
| `status` | `@requirement_status='pending'` | Aktif durum |
| `current_submission_id` | `uuid?` | Geçerli attempt |
| `not_applicable_reason` | `text?` | Yetkili gerekçesi |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | UTC |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,collection_id,field_key)`; `UNIQUE(workspace_id,collection_id,position)`; `UNIQUE(workspace_id,collection_id,id)`; `CHECK (position >= 0 AND jsonb_typeof(config)='object')`; `CHECK (status <> 'not_applicable' OR length(btrim(coalesce(not_applicable_reason,'')))>0)`

**Indexes:** `workspace_id,collection_id,status`; `workspace_id,status,updated_at,id`

**References:** `collection_id>collections.collections.id`; `current_submission_id>collections.submissions.id`

#### `collections.submissions` — T

Immutable attempt after finalize; review attempt-level

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `requirement_id` | `uuid` | Requirement |
| `attempt_no` | `integer` | Artan sürüm |
| `status` | `@submission_status='draft'` | İşleme durumu |
| `value_json` | `jsonb?` | Typed scalar bilgi; file için NULL |
| `submitted_by_type` | `@actor_type` | Aktör tipi |
| `submitted_by_id` | `uuid?` | Session ya da membership opaque ID |
| `finalized_at` | `timestamptz?` | Teslim zamanı |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | UTC |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,requirement_id,attempt_no)`; `UNIQUE(workspace_id,requirement_id,id)`; `CHECK (attempt_no > 0)`

**Indexes:** `workspace_id,requirement_id,created_at DESC`; `workspace_id,status,updated_at,id`

**References:** `requirement_id>collections.requirements.id`

#### `collections.submission_files` — T

Submission N file link; document ownership stays Documents

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `submission_id` | `uuid` | Attempt |
| `file_object_id` | `uuid` | Finalized object |
| `position` | `integer` | Dosya sırası |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,file_object_id)`; `UNIQUE(workspace_id,submission_id,position)`; `CHECK (position >= 0)`

**References:** `submission_id>collections.submissions.id`; `file_object_id>documents.file_objects.id`

#### `collections.reviews` — T

Append-only review decision

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `requirement_id` | `uuid` | İncelenen requirement |
| `submission_id` | `uuid` | Aktif attempt |
| `reviewer_membership_id` | `uuid` | Yetkili reviewer |
| `decision` | `@review_decision` | Kabul/ret |
| `reason` | `text?` | Alıcıya görünür ret gerekçesi |
| `requirement_version` | `bigint` | Concurrency snapshot |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,submission_id)`; `CHECK (decision <> 'rejected' OR length(btrim(coalesce(reason,'')))>0)`

**Indexes:** `workspace_id,requirement_id,created_at DESC`

**References:** `requirement_id>collections.requirements.id`; `submission_id>collections.submissions.id`; `reviewer_membership_id>workspace.memberships.id`

#### `collections.state_history` — T

Collection transition audit (domain)

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_id` | `uuid` | Aggregate |
| `from_status` | `@collection_status?` | Önceki |
| `to_status` | `@collection_status` | Yeni |
| `actor_type` | `@actor_type` | Aktör |
| `actor_id` | `uuid?` | Opaque ID |
| `reason` | `text?` | Gerekçe |
| `aggregate_version` | `bigint` | Transition sırası |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,collection_id,aggregate_version)`

**References:** `collection_id>collections.collections.id`

### access


#### `access.recipient_links` — T

Hashed reusable but expiring scoped link

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_id` | `uuid` | Talep |
| `link_epoch` | `integer` | Collection generation |
| `secret_hash` | `bytea` | HMAC SHA-256 |
| `key_version` | `smallint` | Anahtar revizyonu |
| `policy` | `@access_policy` | Link/OTP |
| `expires_at` | `timestamptz` | Expiry |
| `revoked_at` | `timestamptz?` | İptal |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(secret_hash)`; `UNIQUE(workspace_id,collection_id,id)`; `CHECK (link_epoch >= 0)`

**Indexes:** `workspace_id,collection_id,expires_at`

**References:** `collection_id>collections.collections.id`

#### `access.otp_challenges` — T

Bound OTP challenge

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `link_id` | `uuid` | Davet bağlantısı |
| `code_hash` | `bytea` | HMAC salted/context bound |
| `key_version` | `smallint` | Anahtar sürümü |
| `attempt_count` | `smallint=0` | Başarısız deneme |
| `max_attempts` | `smallint=5` | Deneme üst sınırı |
| `expires_at` | `timestamptz` | Expiry |
| `consumed_at` | `timestamptz?` | Tek seferlik kullanım |
| `revoked_at` | `timestamptz?` | İptal |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `CHECK (attempt_count >= 0 AND max_attempts > 0 AND attempt_count <= max_attempts)`

**Indexes:** `workspace_id,link_id,created_at DESC`

**References:** `link_id>access.recipient_links.id`

#### `access.recipient_sessions` — T

Scoped recipient cookie grant

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `link_id` | `uuid` | Kaynak link |
| `collection_id` | `uuid` | Scope |
| `link_epoch` | `integer` | Generation |
| `secret_hash` | `bytea` | Opaque session HMAC |
| `key_version` | `smallint` | Anahtar |
| `expires_at` | `timestamptz` | Absolute expiry |
| `revoked_at` | `timestamptz?` | İptal |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(secret_hash)`

**Indexes:** `workspace_id,collection_id,expires_at`

**References:** `link_id>access.recipient_links.id`; `collection_id>collections.collections.id`

### documents


#### `documents.upload_sessions` — T

Upload reservation; one finalize only

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `submission_id` | `uuid?` | Attempt; null CSV ops |
| `purpose` | `varchar(20)` | submission/contact_import |
| `actor_type` | `@actor_type` | Uploader type |
| `actor_id` | `uuid` | Scoped recipient session or membership |
| `reservation_id` | `uuid` | Billing reservation |
| `status` | `@upload_status='reserved'` | State |
| `staging_key` | `text` | Random object key |
| `expected_size` | `bigint` | Bytes |
| `expected_sha256` | `bytea` | Client checksum |
| `original_name` | `varchar(255)` | Sanitized filename |
| `claimed_mime` | `varchar(120)` | Client MIME |
| `expires_at` | `timestamptz` | Expiry |
| `finalized_at` | `timestamptz?` | Finalization |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(staging_key)`; `CHECK (expected_size>0 AND octet_length(expected_sha256)=32)`; `CHECK ((purpose='submission' AND submission_id IS NOT NULL) OR (purpose='contact_import' AND submission_id IS NULL))`

**Indexes:** `workspace_id,status,expires_at`

**References:** `submission_id>collections.submissions.id`; `reservation_id>billing.usage_reservations.id`

#### `documents.file_objects` — T

Metadata only; exact immutable storage identity

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `upload_session_id` | `uuid` | One upload session |
| `status` | `@file_status='pending_scan'` | File scan lifecycle |
| `original_name` | `varchar(255)` | Safe filename |
| `size_bytes` | `bigint` | Verified bytes |
| `sha256` | `bytea` | Verified checksum |
| `verified_mime` | `varchar(120)?` | Sniffed type |
| `staging_version` | `text` | Pinned provider version |
| `clean_key` | `text?` | Clean object key |
| `clean_version` | `text?` | Clean version |
| `quarantine_key` | `text?` | Isolated object key |
| `quarantine_version` | `text?` | Pinned quarantine version |
| `deleted_at` | `timestamptz?` | Physical deletion confirmed |
| `version` | `bigint=1` | Concurrency |
| `updated_at` | `timestamptz=now()` | UTC |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,upload_session_id)`; `CHECK (size_bytes>0 AND octet_length(sha256)=32)`; `CHECK (status<>'clean' OR (clean_key IS NOT NULL AND clean_version IS NOT NULL AND verified_mime IS NOT NULL))`

**Indexes:** `workspace_id,status,created_at`

**References:** `upload_session_id>documents.upload_sessions.id`

#### `documents.scan_attempts` — T

Scan history, exact version

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `file_object_id` | `uuid` | File |
| `attempt_no` | `integer` | Retry counter |
| `scanned_version` | `text` | Pinned staging version |
| `engine_version` | `varchar(100)` | Scanner/version |
| `signature_version` | `varchar(100)?` | Signature version |
| `result` | `@scan_result` | Verdict |
| `error_code` | `varchar(80)?` | Safe error |
| `finished_at` | `timestamptz` | Scan completed |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,file_object_id,attempt_no)`; `CHECK (attempt_no>0)`

**References:** `file_object_id>documents.file_objects.id`

#### `documents.deletion_tasks` — T

Durable reference to version-specific erase

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `file_object_id` | `uuid` | File |
| `zone` | `@storage_zone` | Bucket zone |
| `object_key` | `text` | Opaque key |
| `object_version` | `text` | Exact version |
| `status` | `@job_status` | State |
| `attempts` | `integer=0` | Retry count |
| `completed_at` | `timestamptz?` | Deletion confirmed |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,zone,object_key,object_version)`

**Indexes:** `workspace_id,status,created_at`

**References:** `file_object_id>documents.file_objects.id`

### automation


#### `automation.reminder_policies` — T

Reusable reminder policy

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `name` | `varchar(120)` | Policy name |
| `enabled` | `boolean=true` | Enabled |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

#### `automation.reminder_rules` — T

Relative offsets, MVP finite reminders

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `policy_id` | `uuid` | Policy |
| `rule_key` | `varchar(80)` | Stable key |
| `offset_days` | `integer` | Signed day offset |
| `local_time` | `time` | IANA collection timezone ile |
| `position` | `integer` | Order |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,policy_id,rule_key)`; `UNIQUE(workspace_id,policy_id,position)`

**References:** `policy_id>automation.reminder_policies.id`

#### `automation.collection_policies` — T

Activated collection policy snapshot

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_id` | `uuid` | Collection |
| `source_policy_id` | `uuid?` | Source policy |
| `rules_snapshot` | `jsonb` | Immutable rule configuration |
| `schedule_generation` | `integer=1` | Reschedule version |
| `enabled` | `boolean=true` | Pause |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,collection_id)`

**References:** `collection_id>collections.collections.id`; `source_policy_id>automation.reminder_policies.id`

#### `automation.reminder_schedules` — T

Idempotent due reminder occurrence

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_policy_id` | `uuid` | Snapshot |
| `schedule_generation` | `integer` | Generation |
| `rule_key` | `varchar(80)` | Snapshot rule |
| `due_at` | `timestamptz` | UTC calculated |
| `status` | `@job_status` | Processing state |
| `notification_id` | `uuid?` | Created notification |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,collection_policy_id,schedule_generation,rule_key)`

**Indexes:** `due_at,id WHERE status='queued'`; `workspace_id,collection_policy_id,status`

**References:** `collection_policy_id>automation.collection_policies.id`; `notification_id>automation.notifications.id`

#### `automation.notifications` — T

Message request; no durable document content. N01 (design `docs/evidence/N01.md` §4.3): `last_error_code` added; the payload is
encrypted, bound to its row, and gone in every final state.

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_id` | `uuid?` | Bound collection |
| `kind` | `@notification_kind` | Message kind; N01 writes `invitation` only |
| `delivery_address` | `varchar(256)` | Recipient email; access restricted |
| `locale` | `varchar(10)` | `tr` or `en`: the recipient's language |
| `status` | `@delivery_status` | Overall state; N01 writes `queued`, `sending`, `sent`, `bounced`, `failed` |
| `dedup_key` | `varchar(180)` | Business idempotency; N01: `invitation:{collectionId}:{linkEpoch}` |
| `protected_payload` | `bytea?` | Encrypted short-lived delivery material; NULL in every final state |
| `payload_expires_at` | `timestamptz?` | Secret expiry: the earlier of the link expiry and 72 hours after queueing |
| `last_error_code` | `varchar(80)?` | N01: stored reason of `failed` and `bounced`, or of the last retried attempt; NULL when sent |
| `sent_at` | `timestamptz?` | Provider accepted; not proof of delivery to the mailbox |
| `created_at` | `timestamptz=clock_timestamp()` | Oluşturma zamanı (UTC); not insertable by the runtime role |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id (ON DELETE RESTRICT); CHECK id is UUIDv7; RLS ENABLE + FORCE with the
canonical `tenant_scope` policy (TO PUBLIC; ADR-015 §9 rules 1 and 4). Grants to `docrelay_app` only: `SELECT`; `INSERT` of the 11
columns other than `sent_at` and `created_at`; `UPDATE` of `status`, `protected_payload`, `last_error_code` and `sent_at`. No
`DELETE`, `TRUNCATE`, `REFERENCES` or `TRIGGER`.

**Constraints:** `UNIQUE(workspace_id,dedup_key)`; N01: `CHECK ((status IN ('queued','sending')) = (protected_payload IS NOT NULL))`;
a payload requires `payload_expires_at`; `sent` and `delivered` require `sent_at` and no `last_error_code`; `failed` and `bounced`
require `last_error_code`; `CHECK (last_error_code ~ '^[a-z0-9_]{1,80}$')`; `CHECK (locale IN ('tr','en'))`

**Indexes:** `workspace_id,status,created_at`

**References:** `collection_id>collections.collections.id` (no physical foreign key until K01 creates that table)

#### `automation.delivery_attempts` — T

Provider attempt metadata. N01 (design `docs/evidence/N01.md` §4.3): one row per planned provider call, committed as `sending` before
the call.

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `notification_id` | `uuid` | Notification |
| `attempt_no` | `integer` | Attempt of the job, 1 to 20 |
| `provider` | `varchar(40)` | Provider; `smtp` in N01 |
| `provider_message_id` | `varchar(180)?` | Provider response ID; NULL for SMTP |
| `status` | `@delivery_status` | Outcome; N01 writes `sending`, `sent`, `bounced`, `failed` |
| `error_code` | `varchar(80)?` | Redacted error; `outcome_unknown`: the provider may have accepted the message |
| `finished_at` | `timestamptz?` | Result time; NULL only while `sending` |
| `created_at` | `timestamptz=clock_timestamp()` | Oluşturma zamanı (UTC); not insertable by the runtime role |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id (ON DELETE RESTRICT); CHECK id is UUIDv7; RLS ENABLE + FORCE with the
canonical `tenant_scope` policy (TO PUBLIC; ADR-015 §9 rules 1 and 4). Grants to `docrelay_app` only: `SELECT`; `INSERT` of the 9
columns other than `created_at`; `UPDATE` of `status`, `error_code` and `finished_at`. No `DELETE`, `TRUNCATE`, `REFERENCES` or
`TRIGGER`.

**Constraints:** `UNIQUE(workspace_id,notification_id,attempt_no)`; N01: `CHECK (attempt_no BETWEEN 1 AND 20)`;
`CHECK ((status = 'sending') = (finished_at IS NULL))`; `CHECK (status <> 'failed' OR error_code IS NOT NULL)`;
`CHECK (error_code ~ '^[a-z0-9_]{1,80}$')`

**Indexes:** `UNIQUE workspace_id,notification_id WHERE status <> 'failed' OR error_code = 'outcome_unknown'` (N01,
`uq_delivery_attempts_possible_acceptance`: at most one possibly accepted submission per notification);
`workspace_id,provider,provider_message_id` (not created yet; N03 adds it with the provider webhook)

**References:** `notification_id>automation.notifications.id`

### billing


#### `billing.plans` — G

Global plan catalog

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `code` | `varchar(50)` | starter/professional/business |
| `name` | `varchar(100)` | Display name |
| `active` | `boolean=true` | Sale status |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

**Constraints:** `UNIQUE(code)`

#### `billing.plan_versions` — G

Immutable entitlement version

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `plan_id` | `uuid` | Catalog plan |
| `revision` | `integer` | Version |
| `active_collection_limit` | `integer` | Concurrent active slots |
| `seat_limit` | `integer` | Seats |
| `storage_limit_bytes` | `bigint` | Storage quota |
| `features` | `jsonb='{}'::jsonb` | Feature flags |
| `published_at` | `timestamptz?` | Effective catalog date; B01: null = unpublished hypothesis (the seed); listed only when set and not in the future |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

**Constraints:** `UNIQUE(plan_id,revision)`; `CHECK (revision>0 AND active_collection_limit>=0 AND seat_limit>=0 AND storage_limit_bytes>=0)`

**References:** `plan_id>billing.plans.id`

#### `billing.prices` — G

Region-specific immutable price records

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `plan_version_id` | `uuid` | Entitlement version |
| `region` | `@billing_region` | TR/global |
| `currency` | `char(3)` | TRY/USD |
| `interval_code` | `@billing_interval` | Monthly/yearly |
| `amount_minor` | `bigint` | Minor units |
| `provider` | `varchar(40)?` | Billing adapter |
| `provider_price_id` | `varchar(180)?` | External SKU |
| `valid_from` | `timestamptz` | Effective from |
| `valid_to` | `timestamptz?` | End (exclusive) |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

**Constraints:** `CHECK (amount_minor>=0 AND (valid_to IS NULL OR valid_to>valid_from))`; `CHECK ((region='tr' AND currency='TRY') OR (region='global' AND currency='USD'))`

**Indexes:** `plan_version_id,region,interval_code,valid_from DESC`

**References:** `plan_version_id>billing.plan_versions.id`

**Rule:** İlk hipotez TRY/USD; tax ve provider seçimleri açık. Overlapping active prices application lock ile engellenir.

#### `billing.subscriptions` — T

Billing agreement; provider canonical state

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `price_id` | `uuid` | Immutable price reference |
| `status` | `@subscription_status` | State |
| `provider` | `varchar(40)` | Adapter |
| `provider_subscription_id` | `varchar(180)?` | Provider ID |
| `period_start` | `timestamptz` | Period start |
| `period_end` | `timestamptz` | Period end |
| `trial_end` | `timestamptz?` | Trial expiry |
| `grace_until` | `timestamptz?` | Grace expiry |
| `cancel_at_period_end` | `boolean=false` | Cancellation flag |
| `ended_at` | `timestamptz?` | Closed agreement |
| `provider_updated_at` | `timestamptz?` | Event ordering |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(provider,provider_subscription_id)`; `CHECK (period_end>period_start)`

**Indexes:** `UNIQUE workspace_id WHERE ended_at IS NULL`

**References:** `price_id>billing.prices.id`

#### `billing.entitlements` — T

Effective lean quota snapshot

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `subscription_id` | `uuid` | Current agreement |
| `plan_version_id` | `uuid` | Entitlement source |
| `active_collection_limit` | `integer` | Limit |
| `seat_limit` | `integer` | Limit |
| `storage_limit_bytes` | `bigint` | Limit |
| `features` | `jsonb` | Feature snapshot |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id)`; `CHECK (active_collection_limit>=0 AND seat_limit>=0 AND storage_limit_bytes>=0)`

**References:** `subscription_id>billing.subscriptions.id`; `plan_version_id>billing.plan_versions.id`

#### `billing.usage_accounts` — T

Atomic counter per quota dimension

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `dimension` | `@quota_dimension` | Counter kind |
| `committed` | `bigint=0` | Actual used |
| `reserved` | `bigint=0` | Pending allocation |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,dimension)`; `CHECK (committed>=0 AND reserved>=0)`

#### `billing.usage_reservations` — T

Reserve/commit/release lifecycle

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `usage_account_id` | `uuid` | Quota counter |
| `resource_id` | `uuid` | Opaque source ID |
| `idempotency_key` | `varchar(180)` | Request dedup |
| `admission` | `varchar(48)` | B01: `new_start` or `existing_delivery` (`existing_delivery` only for `storage_bytes`) |
| `quantity` | `bigint` | Units/bytes |
| `status` | `@reservation_status` | Lifecycle |
| `expires_at` | `timestamptz?` | Reservation expiry |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,idempotency_key)`; `CHECK (quantity>0)`; `CHECK (admission IN ('new_start', 'existing_delivery'))` (B01)

**Indexes:** `workspace_id,status,expires_at`

**References:** `usage_account_id>billing.usage_accounts.id`

#### `billing.usage_ledger` — T

Immutable quota delta ledger

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `usage_account_id` | `uuid` | Counter |
| `reservation_id` | `uuid?` | Reservation |
| `operation_key` | `varchar(180)` | Idempotency |
| `committed_delta` | `bigint` | Signed delta |
| `reserved_delta` | `bigint` | Signed delta |
| `reason_code` | `varchar(80)` | Cause |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,operation_key)`; `CHECK (committed_delta<>0 OR reserved_delta<>0)`

**References:** `usage_account_id>billing.usage_accounts.id`; `reservation_id>billing.usage_reservations.id`

#### `billing.webhook_events` — G

Restricted provider ingress; minimal signed event metadata

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `provider` | `varchar(40)` | Adapter |
| `provider_event_id` | `varchar(180)` | External unique event |
| `workspace_hint_id` | `uuid?` | Resolved by trusted mapping |
| `status` | `@webhook_status` | Processing |
| `payload_protected` | `bytea?` | Encrypted minimal event; no card details |
| `payload_expires_at` | `timestamptz?` | Retention |
| `occurred_at` | `timestamptz?` | Provider event time |
| `processed_at` | `timestamptz?` | Applied |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

**Constraints:** `UNIQUE(provider,provider_event_id)`

**Indexes:** `status,created_at`

**References:** `workspace_hint_id>workspace.workspaces.id`

#### `billing.invoices` — T

Provider invoice references, no card data

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `subscription_id` | `uuid` | Subscription |
| `provider` | `varchar(40)` | Adapter |
| `provider_invoice_id` | `varchar(180)` | External reference |
| `currency` | `char(3)` | ISO currency |
| `total_minor` | `bigint` | Amount |
| `status_code` | `varchar(40)` | Provider mapped status |
| `issued_at` | `timestamptz` | Issued UTC |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(provider,provider_invoice_id)`; `CHECK (total_minor>=0)`

**References:** `subscription_id>billing.subscriptions.id`

### exports


#### `exports.export_jobs` — T

Async ZIP request & immutable scope

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `requested_by_membership_id` | `uuid` | Requester |
| `collection_id` | `uuid?` | Single scope |
| `batch_id` | `uuid?` | Batch scope |
| `status` | `@export_status` | State |
| `idempotency_key` | `varchar(120)` | Dedup |
| `expires_at` | `timestamptz` | Artifact TTL |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,idempotency_key)`; `CHECK (num_nonnulls(collection_id,batch_id)=1)`

**Indexes:** `workspace_id,status,created_at`

**References:** `requested_by_membership_id>workspace.memberships.id`; `collection_id>collections.collections.id`; `batch_id>collections.batches.id`

#### `exports.export_items` — T

Immutable manifest pinned version

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `export_job_id` | `uuid` | Job |
| `file_object_id` | `uuid` | Approved clean file |
| `object_version` | `text` | Exact clean version |
| `safe_path` | `text` | Sanitized archive path |
| `size_bytes` | `bigint` | Verified size |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,export_job_id,safe_path)`; `CHECK (size_bytes>0)`

**References:** `export_job_id>exports.export_jobs.id`; `file_object_id>documents.file_objects.id`

#### `exports.export_artifacts` — T

Private ZIP artifact

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `export_job_id` | `uuid` | Job |
| `object_key` | `text` | Private object |
| `object_version` | `text` | Exact version |
| `size_bytes` | `bigint` | ZIP bytes |
| `sha256` | `bytea` | Checksum |
| `expires_at` | `timestamptz` | Expiry |
| `deleted_at` | `timestamptz?` | Deletion |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,export_job_id)`; `CHECK (size_bytes>0 AND octet_length(sha256)=32)`

**References:** `export_job_id>exports.export_jobs.id`

### audit


#### `audit.audit_events` — T

Append-only tenant action metadata. U01 (design `docs/evidence/U01.md` §5.1, OD-U01-7): `metadata` removed; `source_event_id`,
`reason_code` and `occurred_at` added.

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `source_event_id` | `uuid` | The source outbox event id; `UNIQUE(workspace_id,source_event_id)` (one row per event) |
| `actor_type` | `@actor_type` | Actor category (legacy events: `user`) |
| `actor_id` | `uuid?` | Opaque actor ID |
| `action_code` | `varchar(100)` | Allow-listed action code (`AuditCatalog`); pattern CHECK |
| `resource_type` | `varchar(80)` | Allow-listed resource kind; pattern CHECK |
| `resource_id` | `uuid?` | Opaque entity reference |
| `outcome` | `varchar(30)` | `success`/`denied`/`failure` (CHECK) |
| `reason_code` | `varchar(100)?` | Allow-listed per action and outcome; NULL when `success` (CHECK) |
| `correlation_id` | `uuid` | The source event's stored envelope correlation id |
| `occurred_at` | `timestamptz` | The event's occurrence time, preserved |
| `created_at` | `timestamptz=clock_timestamp()` | When the row was written (UTC); not insertable by the runtime role |

PK id; UNIQUE(workspace_id,id); UNIQUE(workspace_id,source_event_id); registry FK workspace_id (ON DELETE RESTRICT); CHECK id is
UUIDv7; RLS ENABLE + FORCE with the canonical `tenant_scope` policy (TO PUBLIC; ADR-015 §9 rules 1 and 4). Grants: `SELECT` and
`INSERT` of the 12 columns other than `created_at` to `docrelay_app` only; no `UPDATE`, `DELETE`, `TRUNCATE`, `REFERENCES` or
`TRIGGER`. Guard triggers `audit_events_no_update_delete` (row) and `audit_events_no_truncate` (statement), ENABLE ALWAYS,
`restrict_violation`: defence in depth, not immutability (the owner can disable them; a superuser bypasses them).

**Indexes:** `workspace_id,occurred_at DESC,id DESC` (list keyset); `workspace_id,resource_id,occurred_at DESC,id DESC`
(`resourceId` filter); the two unique keys.

#### `audit.admin_events` — G

Separate control-plane append-only audit

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `admin_user_id` | `uuid` | Admin identity |
| `workspace_hint_id` | `uuid?` | Affected workspace |
| `operation_code` | `varchar(100)` | Action |
| `ticket_ref` | `varchar(120)?` | Approved support/incident ref |
| `outcome` | `varchar(30)` | Outcome |
| `correlation_id` | `uuid` | Trace |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

**Indexes:** `created_at DESC,id DESC`

**References:** `admin_user_id>identity.users.id`; `workspace_hint_id>workspace.workspaces.id`

### reporting


#### `reporting.collection_projections` — T

Rebuildable collection summary

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `collection_id` | `uuid` | Source aggregate |
| `status` | `@collection_status` | Projected status |
| `assignee_id` | `uuid?` | Membership ID |
| `due_at` | `timestamptz?` | Deadline |
| `required_count` | `integer` | Applicable required |
| `accepted_count` | `integer` | Accepted required |
| `recipient_action_count` | `integer` | Missing/rejected |
| `review_count` | `integer` | Ready for review |
| `source_version` | `bigint` | Monotonic version |
| `updated_at` | `timestamptz=now()` | Projection as-of |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,collection_id)`; `CHECK (required_count>=0 AND accepted_count BETWEEN 0 AND required_count AND recipient_action_count>=0 AND review_count>=0)`

**Indexes:** `workspace_id,status,due_at`; `workspace_id,assignee_id,updated_at DESC,id DESC`

**References:** `collection_id>collections.collections.id`; `assignee_id>workspace.memberships.id`

#### `reporting.daily_metrics` — T

Rebuildable non-content metrics

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `metric_date` | `date` | Workspace local calendar day |
| `completed_collections` | `integer=0` | Completed excluding all-N/A |
| `manual_followups` | `integer=0` | Manual reminders |
| `submission_attempts` | `integer=0` | Attempts |
| `first_pass_accepted` | `integer=0` | First-pass accept |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,metric_date)`; `CHECK (completed_collections>=0 AND manual_followups>=0 AND submission_attempts>=0 AND first_pass_accepted>=0)`

### messaging


#### `messaging.outbox_messages` — T

Durable module event payload

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `event_type` | `varchar(120)` | Contract name |
| `schema_version` | `smallint=1` | Contract revision |
| `aggregate_id` | `uuid` | Aggregate ID |
| `aggregate_version` | `bigint` | Domain revision |
| `correlation_id` | `uuid` | Trace |
| `payload` | `jsonb` | Minimal reference-only event |
| `status` | `@event_status='pending'` | Dispatch state |
| `available_at` | `timestamptz=now()` | Not before |
| `published_at` | `timestamptz?` | Dispatched |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Indexes:** `workspace_id,status,available_at,id`

**Rule:** Event same transaction with domain; global dispatch uses queue pointer, not raw payload.

#### `messaging.inbox_messages` — T

Consumer dedup record

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `consumer` | `varchar(100)` | Handler name |
| `message_id` | `uuid` | Outbox event ID |
| `processed_at` | `timestamptz=now()` | Commit time |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,consumer,message_id)`

#### `messaging.jobs` — T

Tenant-scoped background job payload

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `job_type` | `varchar(100)` | Scan/notify/export/etc |
| `resource_id` | `uuid` | Source ID |
| `idempotency_key` | `varchar(180)` | Business key |
| `payload` | `jsonb='{}'::jsonb` | Reference-only parameters |
| `status` | `@job_status='queued'` | Durable business state |
| `last_error_code` | `varchar(80)?` | Redacted failure |
| `attempt_fence` | `integer=0` | Highest started/finalized scheduler attempt (monotonic; ADR-016 §2a). Separate from `version` |
| `version` | `bigint=1` | Concurrency |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,idempotency_key)`

**Indexes:** `workspace_id,status,created_at`

#### `messaging.dispatch_queue` — Q

Global narrow scheduler envelope; no PII/payload

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_hint_id` | `uuid` | Verified tenant pointer |
| `job_id` | `uuid` | Opaque tenant job ID |
| `status` | `@job_status='queued'` | Lease state |
| `available_at` | `timestamptz` | Due |
| `lease_until` | `timestamptz?` | Claim expiry |
| `lease_token` | `uuid?` | Fencing token |
| `attempt_count` | `integer=0` | Attempts |
| `max_attempts` | `integer=8` | Retry limit |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |
| `lane` | `varchar(16)='default'` | Queue lane: `default` or `email` (ADR-016 Amendment A2, N01); inserted by the runtime role, read by the scheduler, never updated |

**Constraints:** `UNIQUE(workspace_hint_id,job_id)`; `CHECK (attempt_count>=0 AND max_attempts>0)`; `CHECK (lane IN ('default','email'))`

**Indexes:** `lane,available_at,id WHERE status='queued'`; `lease_until,id WHERE status='running'`

**References:** `workspace_hint_id>workspace.workspaces.id`; `job_id>messaging.jobs.id`

**Rule:** Dedicated scheduler role only; API enqueue capability separated. Tenant payload opened only scoped transaction.

#### `messaging.idempotency_requests` — T

API mutation idempotency, no sensitive response body

| Column | Type / NULL / default | Description |
|---|---|---|
| `id` | `uuid` | Uygulamada üretilen UUIDv7; PK |
| `workspace_id` | `uuid` | Tenant sınırı; zorunlu |
| `actor_scope_hash` | `bytea` | Actor scope digest |
| `operation` | `varchar(100)` | Endpoint/action |
| `idempotency_key` | `varchar(120)` | Client key |
| `request_hash` | `bytea` | Canonical digest |
| `resource_id` | `uuid?` | Result entity |
| `status_code` | `integer?` | HTTP result |
| `expires_at` | `timestamptz` | Replay TTL |
| `created_at` | `timestamptz=now()` | Oluşturma zamanı (UTC) |

PK id; UNIQUE(workspace_id,id); registry FK workspace_id; RLS.

**Constraints:** `UNIQUE(workspace_id,actor_scope_hash,operation,idempotency_key)`

**Indexes:** `workspace_id,expires_at`

## 09 — Enum dictionary

| Enum | Codes |
|---|---|
| `workspace_status` | `active`, `suspended`, `deletion_pending`, `deleted` |
| `membership_role` | `owner`, `admin`, `member`, `viewer` |
| `membership_status` | `active`, `suspended`, `removed` |
| `invitation_status` | `pending`, `accepted`, `revoked`, `expired` |
| `contact_type` | `person`, `organization` |
| `import_status` | `draft`, `queued`, `running`, `completed`, `failed`, `cancelled` |
| `template_status` | `draft`, `published`, `archived` |
| `requirement_type` | `file`, `short_text`, `long_text`, `number`, `date`, `single_choice` |
| `collection_status` | `draft`, `active`, `completed`, `cancelled`, `archived` |
| `batch_status` | `draft`, `queued`, `running`, `completed`, `partial_failed`, `failed`, `cancelled` |
| `batch_item_status` | `pending`, `created`, `failed`, `skipped` |
| `requirement_status` | `pending`, `uploaded`, `ready_for_review`, `accepted`, `rejected`, `not_applicable`, `quarantined` |
| `submission_status` | `draft`, `pending_scan`, `ready_for_review`, `accepted`, `rejected`, `quarantined`, `superseded`, `abandoned` |
| `review_decision` | `accepted`, `rejected` |
| `access_policy` | `link_only`, `email_otp` |
| `upload_status` | `reserved`, `finalized`, `expired`, `aborted` |
| `file_status` | `pending_scan`, `clean`, `quarantined`, `scan_failed`, `deleted` |
| `scan_result` | `clean`, `infected`, `invalid`, `error` |
| `storage_zone` | `staging`, `clean`, `quarantine` |
| `notification_kind` | `invitation`, `reminder`, `correction`, `completion`, `team_invite` |
| `delivery_status` | `queued`, `sending`, `sent`, `delivered`, `bounced`, `failed`, `suppressed`, `cancelled` |
| `job_status` | `queued`, `running`, `succeeded`, `failed`, `dead`, `cancelled` |
| `subscription_status` | `trialing`, `active`, `past_due`, `suspended`, `cancelled`, `expired` |
| `billing_region` | `tr`, `global` |
| `billing_interval` | `monthly`, `yearly` |
| `quota_dimension` | `active_collections`, `seats`, `storage_bytes` |
| `reservation_status` | `reserved`, `committed`, `released`, `expired` |
| `export_status` | `queued`, `running`, `ready`, `failed`, `expired`, `revoked` |
| `privacy_status` | `requested`, `approved`, `processing`, `completed`, `denied`, `failed` |
| `privacy_kind` | `export`, `erase`, `rectify` |
| `actor_type` | `user`, `recipient`, `system`, `platform_admin` |
| `event_status` | `pending`, `processing`, `published`, `dead` |
| `webhook_status` | `received`, `processing`, `processed`, `failed`, `dead` |

## 10 — Traceability

| PRD | Ownership |
|---|---|
| FR-001–005 | identity, workspace |
| FR-010–016 | contacts, templates |
| FR-020–026 | collections, billing, access |
| FR-030–036 | access, collections, documents |
| FR-040–046 | documents, collections, exports |
| FR-050–055 | automation, messaging |
| FR-060–065 | reporting, audit, billing |

## 11 — Kaynaklar

Internal: DocRelay PRD v0.1, SAD v0.1, UX Screen Spec v0.1, UI Design System v0.1. External (15 Nov 2026):
- https://www.postgresql.org/docs/current/ddl-rowsecurity.html
- https://www.npgsql.org/efcore/mapping/json.html
- https://www.npgsql.org/efcore/release-notes/10.0.html
- https://learn.microsoft.com/en-us/aspnet/core/security/authentication/customize-identity-model?view=aspnetcore-10.0
