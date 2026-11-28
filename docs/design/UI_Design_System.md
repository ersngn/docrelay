# DocRelay — UI Design System v0.1

14 Kasım 2026 · Tasarım önerisi

## 01 / Foundations & brand

Tek ürün, üç yüzey: Business, Recipient, Platform Admin. PRD ve UX v0.1 ile uyumlu öneri; bu taslak iş kurallarını değiştirmez.

| Token / bileşen | Kural / değer |
|---|---|
| Marka | Relay Blue #2459D9 · Midnight Navy #101C35 · Sky #78A5FF. Belge + ok logo konsepti; ticari marka onayı bekleniyor. |
| Tasarım hedefi | Sakin, yoğun veriye uygun, eylem odaklı; alıcıya güven veren sade mobil deneyim. |
| Tipografi | Inter 400/500/600/700; sistem sans-serif fallback. Latin extended ve Türkçe karakter testleri; font dosyası pakete dahil değil. |
| Token katmanları | Brand → semantic (light/dark) → component variant. Figma Color variable: semantic/primary, semantic/text; CSS --dr-primary. |
| Tema | Sistem tercihi başlangıç önerisi; Business/Ops Light/Dark/System; alıcı sistem tercihi. Tema tercihi yerel tutulur, belge verisi tutulmaz. |
| Dil | TR/EN, başlıklar sentence case; UI metinleri anahtar ile. İşletmenin yazdığı belge başlıkları otomatik çevrilmez. |

Kaynak: DocRelay PRD v0.1 ve UX Screen Specification v0.1. MVP dışındaki özellikler bu tasarım sistemiyle MVP’ye alınmaz.

## 02 / Color & contrast

Semantic token değerleri. Marka dekoru ile iş durumu ayrıdır. Normal metin 4,5:1; gerekli arayüz sınırı ve odak 3:1 hedefi.

| Token / bileşen | Kural / değer |
|---|---|
| canvas | #F5F7FB  /  #0B1324 |
| surface | #FFFFFF  /  #142039 |
| subtle | #EDF2F9  /  #1D2C46 |
| text | #101C35  /  #F1F5FC |
| muted | #475569  /  #B7C5DA |
| border | #CBD5E1  /  #354661 |
| control | #64748B  /  #8293AE |
| primary | #2459D9  /  #78A5FF |
| primary-hover | #1E48B6  /  #99BAFF |
| primary-pressed | #193B95  /  #B4CCFF |
| on-primary | #FFFFFF  /  #101C35 |
| focus | #2459D9  /  #78A5FF |
| link | #1D4ED8  /  #99BAFF |
| success | #047857  /  #80E0B4 |
| success-bg | #E6F6EF  /  #153A32 |
| warning | #854D0E  /  #F9D477 |
| warning-bg | #FEF3C7  /  #44331A |
| error | #B91C1C  /  #FFACAC |
| error-bg | #FEE2E2  /  #45252E |
| info | #1D4ED8  /  #A8C5FF |
| info-bg | #E8F0FF  /  #203858 |
| neutral | #475569  /  #B7C5DA |
| neutral-bg | #EDF2F9  /  #263650 |
| disabled-bg | #E2E8F0  /  #263650 |
| disabled-text | #475569  /  #A8B5CA |

Sıra Light / Dark. border yalnız ayırıcı; input gibi görünür sınır gereken yerde control. Warning marka tonu #A16207, pastel zemin metni #854D0E. Kontrast doğrulaması paket içindeki raporda; tam WCAG uyumluluk testi değildir.

## 03 / Typography, spacing & layout

4 px alt birim, 8 px ana grid. Responsive değerler UX v0.1 ile tutarlı tutulur.

| Token / bileşen | Kural / değer |
|---|---|
| display | 32 px / 40 px · weight 700 |
| page | 28 px / 36 px · weight 600 |
| section | 20 px / 28 px · weight 600 |
| body-lg | 16 px / 24 px · weight 400 |
| body | 14 px / 20 px · weight 400 |
| caption | 12 px / 16 px · weight 400 |
| label | 14 px / 20 px · weight 500 |
| Spacing | 0, 4, 8, 12, 16, 20, 24, 32, 40, 48, 64 px. |
| Radius | 6 / 8 / 12 / 16 px; pill 9999 px. Card 12, input/button 8. |
| Control sizing | 32 compact, 40 default, 48 large; mobilde hit area ≥44 px. |
| Layout | <768 drawer; 768–1199 collapsible sidebar; ≥1200 sidebar 240 px; ≥1440 geniş görünüm. Header 64 px. |
| Page gutters | Mobil 16, tablet 24, desktop 32 px. Recipient içerik max 640 px. 320 px reflow. |
| Motion & elevation | 120/180/240 ms; reduced motion sıfır. Gölge sadece popover/dialog ve gerekli elevation; focus ring 2 px + 2 px offset. |
| Icons | Lucide, 16/20/24 px; 2 px stroke; ikon-only erişilebilir ad; durum simgesi etiketle. |

Tablo verileri tabular-nums, sağa hizalı sayılar. 12 px kritik form metni için değil. Font boyutu rem; metin %200 büyütülebilir.

## 04 / Core components

Figma component set adı / variant property / state. Ölçüler minimumdur; metin uzadığında yükseklik büyüyebilir.

| Token / bileşen | Kural / değer |
|---|---|
| Button | Primary/Secondary/Ghost/Danger; sm/md/lg; default/hover/pressed/focus/disabled/loading. Tek ana CTA; loading metni kaybolmaz. Danger yalnız geri alınamaz eylem. |
| IconButton | 32/40/48; mobil 44 hit area; tooltip + accessible name. Pressed toggle için aria-pressed. |
| TextField / Textarea | Label, required, hint, value, error, read-only, disabled. Input 40/48; textarea min 96; error mesajı alanla bağlı. |
| Select / Combobox | Arama, tekli veya çoklu, no results, loading; keyboard navigation; label sabit. Uzun seçenek satır sarar. |
| Checkbox / Radio / Switch | Checkbox toplu seçimde mixed; radio tek seçim; switch anında ayar. Formda değişiklik kaydet gerekiyorsa checkbox kullan. |
| Date / Number / OTP | Locale biçimi, date-only timezone değişmez; sayı local parse; OTP tek input ve paste/autofill, maskeleme ve resend cooldown. |
| Tabs / Breadcrumb | Aktif öğe underline + metin; keyboard; breadcrumb en çok gerekli hiyerarşi. Mobil yatay scroll yalnız tab grubu. |
| Dialog / Drawer | Başlık, açıklama, cancel, primary; 480–640 px; focus trap/restore, Escape güvenli kapatır. Silme için ikinci onay ve gerekçe. |
| Toast / Banner / InlineError | Başarı toast 5 sn; kalıcı hata ekranda; role=status veya alert uygun durumda. Kritik durum toast’a bırakılmaz. |
| Empty / Skeleton / Error | İlk kullanım, filtre sonucu yok, erişim yok, offline/error farklı; skeleton ölçü korur, ARIA busy ve reduced motion. |

Form hatası yalnız renk ile değil; hata metni + ikon, gerekirse sayfa özeti. Disabled aksiyonun açıklaması ulaşılabilir. Yetki yalnız frontend ile yönetilmez.

## 05 / Document-specific components

Business ve Recipient portalının fark yaratan domain bileşenleri. UI server state ile senkronize olur.

| Token / bileşen | Kural / değer |
|---|---|
| CollectionRow / Card | Başlık, alıcı, status, accepted/required, deadline, assignee. Overdue bağımsız. Mobil kart; bulk checkbox scope açık. |
| RequirementCard | Tip, başlık, açıklama, zorunlu/opsiyonel, limit, state, sonraki aksiyon. Recipient iç not/eskileri görmez. |
| StatusBadge | Tone + ikon + açık etiket. Collection, requirement, access, delivery ayrı semantic sözlük. |
| Progress / KPI | Business: accepted + yetkili istisna / required; istisna ayrıca. Recipient: teslim vs kabul ayrı. 0 denominator için yüzde yok. |
| UploadDropzone | Pick files ve kamera alternatifi; format ve limit backend’den; drag optional. Mobil 48 px CTA. Dosya metadata güvenli gösterilir. |
| FileItem / Pipeline | Queued → uploading → finalize → scan → review-ready. Retry/cancel mümkünse; yalnız server onayı teslim sayılır; karantinada preview yok. |
| ReviewPanel | Güncel temiz sürüm, metadata, Accept / Reject; ret nedeni zorunlu ve alıcıya görünür. 409 durumunda refresh; eski sürümde karar yok. |
| Builder / Stepper | 1 başlangıç 2 requirements 3 delivery 4 review/send. Reorder buton alternatifi; autosave durumu; unsaved dialog; send server validation. |
| BatchResult / Job | Queued/running/succeeded/partial/failed; toplam ve sonuç sayıları; sadece başarısızları retry. Delivery ve create ayrımı. |
| UsageMeter / AuditRow | Limit ve kullanım birimi; upgrade yalnız yetkili. Audit read-only, maskeli bilgi; sent != delivered. |

E-posta/OTP, 25 MB örnek limit, retention ve quota politikaları PRD açık kararlarıdır; bileşenler bunları sabit varsaymaz.

## 06 / Status mapping

Badge = renk + ikon + metin. Gecikme hesaplanan nitelik, erişim durumu Collection yaşam döngüsü değildir.

| Token / bileşen | Kural / değer |
|---|---|
| Draft | Taslak  /  neutral  /  file |
| Active | Aktif  /  info  /  play |
| Completed | Tamamlandı  /  success  /  check |
| Cancelled | İptal edildi  /  neutral  /  x |
| Archived | Arşivlendi  /  neutral  /  archive |
| Pending | Belge/bilgi bekleniyor  /  neutral  /  clock |
| Uploaded | Güvenlik kontrolünde  /  info  /  shield |
| ReadyForReview | İnceleme bekliyor  /  info  /  eye |
| Accepted | Kabul edildi  /  success  /  check |
| Rejected | Düzeltme gerekli  /  error  /  alert |
| NotApplicable | Gerekli değil  /  neutral  /  minus |
| Quarantined | Dosya işlenemedi  /  error  /  shield-alert |
| Overdue | Gecikmiş  /  warning  /  clock |
| LinkExpired | Bağlantı süresi doldu  /  warning  /  link |
| Revoked | Erişim iptal edildi  /  error  /  lock |

Draft/Active/Completed/Cancelled/Archived: Collection. Pending–Quarantined: Requirement. Overdue ayrı flag; LinkExpired/Revoked erişim. Upload geçici transfer durumu backend Uploaded ile karıştırılmaz. Review bekleyen alıcıya hatırlatma gönderilmez.

## 07 / Patterns, accessibility & localization

Uygulama genelinde erişilebilir ve güvenli etkileşim için ortak kurallar.

| Token / bileşen | Kural / değer |
|---|---|
| Business shell | Sabit erişilebilir nav, workspace switcher, New Collection CTA; yetki bazlı görünüm. Tablo toolbar, filtre, pagination; empty/error ayrı. |
| Recipient shell | İşletme adı, dil, son tarih, checklist; sticky CTA güvenli alan payı ile. OTP öncesi hassas metadata yok. Aydınlatma ve rıza ayrı. |
| Platform Admin | Aynı token; belirgin Ops etiketi; tenant geçişi ve audit; belge içeriği rutin gösterilmez. Hassas aksiyon re-auth. |
| Keyboard | Skip link, mantıklı sıra, visible focus, modal focus restore; drag/drop alternatif; Enter/Space semantiği; focus sticky UI altında kalmaz. |
| Accessible state | ARIA live polite upload/save; critical error alert; status label; 200% zoom ve 320 px reflow; tablo scroll bölgesi gerekirse ayrı. |
| TR/EN | Sentence case; locale tarih/para; fatura bölgesine göre para birimi. 30.11.2026 vs locale EN; TR uzun etiketlerde wrap. |
| Errors | 401/403/404 güvenli mesaj; 409 yenile, 413/415 limit/tür, 429 süre, 5xx retry. Başarı ancak backend doğruladığında. |
| Privacy | Belge adı/e-posta/token analytics yok; preview ve export yetkisi sunucuda. Örnek/veri maskeli; gerçek belgeyle prototip testi yok. |

WCAG 2.2 AA hedefi: https://www.w3.org/TR/WCAG22/ . Lighthouse/axe, keyboard, VoiceOver/NVDA, iOS Safari/Android Chrome ve gerçek kullanıcı testleri release şartı.

## 08 / Figma & engineering handoff

Tek token kaynağı; komponent ve ekran sürümlemeleri ayrılır. Bu paket canlı Figma dosyası veya production React kütüphanesi değildir.

| Token / bileşen | Kural / değer |
|---|---|
| Figma pages | 00 Cover · 01 Foundations · 02 Components · 03 Domain Patterns · 04 Business · 05 Recipient · 06 Ops · 07 States · 08 Archive. |
| Variables | Brand; Semantic Light/Dark; Dimensions; Typography text styles. JSON mode verisini Figma’da koleksiyon ve alias ile eşleştir; plugin import garantisi yok. |
| Variants | Component/Button: intent, size, state, icon, loading. RequirementCard: type/status/role. Auto Layout, hug/fill, min height; named slots. |
| Screen IDs | AUTH-01–04; BUS-01–20; REC-01–05; ADM-01–04. Frame adı: BUS-03 / Builder / Desktop / Default / TR. |
| Implementation | tokens.css ortak; tailwind.css @theme inline alias; Next.js root data-theme ve SSR preference. React bileşenleri ayrıca geliştirilecek; token dışında hex yok. |
| Testing | Storybook: her variant light/dark + TR/EN + 320/768/1440 + keyboard. Visual regression ve contrast checks CI; domain status fixture. |
| Governance | v0.1 proposal; semantic token/contract breaking change major. Yeni komponent: UX ID, a11y, variants, docs, test, review. |
| Open decisions | Logo/ad, tema tercihi, font onayı, plan/kota, OTP, dosya sınırları, erişim yetkisi, retention, legal ve kullanıcı testleri. |

Tailwind v4 theme: https://tailwindcss.com/docs/theme . Önce foundations ve primitive’ler; ardından Builder, Review ve Recipient. 33 ekran high-fidelity tasarımı ayrı aşamadır.

