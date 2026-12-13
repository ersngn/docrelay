# UX Analysis &
Screen Specification

DOCRELAY  /  Universal Document Collection & Automation

Versiyon 0.1  •  14 Kasım 2026  •  Tasarım ve geliştirme öncesi taslak

### 01 / Ürün çerçevesi

Kaynak: DocRelay PRD v0.1 (13.11.2026). Türkiye öncelikli, TR/EN ve Türkiye/global eş zamanlı lansman; sektör bağımsız tek ürün. Bu doküman PRD’yi değiştirmez; açık tasarım önerileri karar listesinde işaretlenmiştir.

| Yüzey | Birincil amaç | Kapsam |
| --- | --- | --- |
| Business Portal | Belge/bilgi talep et, kontrol et, kapat | Masaüstü öncelikli responsive web |
| Recipient Portal | Hesap açmadan güvenli teslim | Mobil öncelikli responsive web |
| Platform Ops | Sağlık, ödeme, abuse ve iş kuyruğu | İç kullanım; belge içeriği yok |

### Belgenin kullanımı

33 ekran spesifikasyonu; ekran kimlikleri, route önerileri, roller, PRD gereksinim izleri, bileşenler, davranışlar, hata/validasyon ve kabul koşulları. Ayrıca durum sözlüğü, wireframe şemaları, test planı ve açık kararlar.

**P0** — PRD MVP akışları. Ops ve destek yüzeyleri mevcut PRD operasyon gereksinimlerinin önerilen minimum kullanıcı arayüzü; ayrı geniş yönetim ürünü değil.

**P1/P2** — Recurring Collection, koşullu formlar, entegrasyonlar, AI/OCR, WhatsApp/SMS ve yerel mobil uygulama bu sürümde tasarlanmaz.

**Durum** — Kullanıcı testi yapılmadı; yüksek sadakatli Figma tasarımı değil. Rotalar, ölçüler, mikro metin ve yönetim ayrıntıları tasarım önerisidir.

## 02 / Personalar, JTBD ve navigasyon

| Rol / kod | İhtiyaç ve ana görev |
| --- | --- |
| Owner (O) | Plan, ekip, hesap ve güvenlik yönetimi; tüm operasyon |
| Admin (A) | Ekip ve operasyon; Owner ve billing sınırlarına tabi |
| Member (M) | Atanmış talepleri oluşturma, inceleme ve takip |
| Viewer (V) | Yetkilendirildiği kapsamda görüntüleme; indirme ayrı izin |
| Recipient (R) | Telefonla ne istendiğini görme, belge ve bilgi teslimi |
| Ops / Support | Sistem ve abonelik operasyonu; rutin dosya erişimi yok |

### Navigasyon ağacı

Public: /tr ve /en → Features / Solutions / Templates / Pricing / Security / Legal → Login / Sign up. Ülke seçimi fatura ülkesini otomatik değiştirmez.

```text
Business / Workspace Switcher  ·  + New Collection
Dashboard  |  Collections (Batch detail)  |  Reviews
Contacts (Groups / Import)  |  Templates  |  Automation  |  Activity
Team  |  Billing & Usage  |  Settings  |  Help
Recipient: Davet → OTP (varsa) → Checklist → Öğeler → Özet
Ops: Dashboard → Workspaces/Subscriptions → Jobs/Incidents → Security/Audit
```

**Navigasyon kuralları** — Yetkisiz menü gizlenir veya açıklamalı erişim engeli gösterir; API her zaman doğrular. Workspace değişince route ve cache temizlenir. Liste filtreleri URL durumunda; hassas içerik/token query parametresinde tutulmaz.

## 03 / Durum sözlüğü ve gösterim kuralları

| Collection | TR arayüz etiketi | Aksiyon |
| --- | --- | --- |
| Draft | Taslak | Düzenle / gönder |
| Active | Aktif | İncele / hatırlat / iptal |
| Completed | Tamamlandı | Dışa aktar / yetkili yeniden aç |
| Cancelled | İptal edildi | Yeni teslim yok; yetkili yeniden aç |
| Archived | Arşivlendi | Kapalı kayıt görünümü; retention sürer |

| Requirement | Alıcıya gösterim | Bekleyen taraf |
| --- | --- | --- |
| Pending | Belge/bilgi bekleniyor | Alıcı |
| Uploaded | Güvenlik kontrolünde | Sistem |
| ReadyForReview | İnceleme bekliyor | İşletme |
| Accepted | Kabul edildi | — |
| Rejected | Düzeltme gerekli | Alıcı |
| NotApplicable | Gerekli değil | — |
| Quarantined | Dosya işlenemedi | Alıcı (güvenli yeniden deneme) |

**İlerleme** — İşletme: kabul edilen veya yetkili istisna verilmiş zorunlu öğe / tüm zorunlu öğeler. İstisna adedi ayrıca gösterilir. Alıcı: teslim edilen öğe sayısı ve kabul adedi ayrı; review bekleyen teslim alındı olarak gösterilir.

**Gecikme ve link** — Overdue bağımsız rozet; son tarih geçmiş ve zorunlu eksik varsa. LinkExpired / Revoked erişim durumu; Collection durumunu değiştirmez. Karantina için otomatik reminder kapsamı PRD BR-03/FR-052 ile uyumlu olarak ayrı karar; varsayılan ayrı güvenli yeniden yükleme bildirimi.

**Renk** — Durum yalnız renkle verilmez: ikon, açık etiket ve gerektiğinde açıklama. Completed ≠ sadece uploaded.

## 04 / Uçtan uca görev akışları

**J-01 İlk değer** — Sign up → Verify → Workspace → New Collection → Önizleme → Gönder → Dashboard. Hedef: ilk gönderim ≤10 dk; Builder tek başına ≤3 dk.

**J-02 Tekli toplama** — Contact seç/ekle → şablon veya boş → öğeler → son tarih/reminder/OTP → önizleme → gönderim kaydı → alıcı teslimi → review → kapanış.

**J-03 Toplu toplama** — CSV/grup → şablon → seçili alıcılar → kota ve hata önizleme → onay → batch sonuçları → her alıcı ayrı collection; yalnız hatalıları tekrar dene.

**J-04 Mobil teslim** — Davet → doğrulama (varsa) → checklist → kamera/PDF veya form → kayıt/scan → özet; alıcı sekmeyi kapatıp aynı geçerli linkle dönebilir.

**J-05 Ret ve yeniden yükleme** — Review → gerekçeli ret → alıcıya bildirim → yeni sürüm → güvenlik taraması → inceleme → kabul; önceki kararlar korunur.

**J-06 Çıkış / retention** — Yetkili export → job → kısa ömürlü indirme → saklama tarihi → silme talebi/job → durum ve audit; hukuki engel varsa durdur.

**J-07 Kota / ödeme** — Kota uyarısı → Owner plan ekranı → checkout → doğrulanmış ödeme → limit güncellemesi; ödeme gecikmesinde mevcut teslimlere tanımlı grace politikası.

### Sistem mesajları

Davet, ret, hatırlatma ve operasyon bildirimi şablonları TR/EN. E-posta: gönderen işletme, genel işlem adı (hassas başlık hariç), son tarih ve güvenli link; ek belge yok. Pazarlama mesajları işlem bildirimlerinden ayrıdır.

## 05 / Ekran spesifikasyonları  ·  01–02

### AUTH-01  Giriş / Sign in

Route: /login  •  Rol: İşletme kullanıcısı  •  PRD: FR-001,005

**Bileşen ve alanlar** — E-posta, parola, göster/gizle, beni hatırla (oturum politikası), giriş, parola sıfırla, kayıt, dil seçici.

**Aksiyon ve akış** — Başarılı giriş → son yetkili workspace veya seçim; doğrulanmamış hesap → AUTH-03; MFA etkinse ikinci doğrulama.

**Validasyon / durumlar** — E-posta biçimi ve zorunlu alanlar; yanlış kimlik bilgisine genel hata; rate limit; oturum süresi dolduğunda tekrar giriş; parola yöneticisine izin.

**Kabul kriteri** — Geçersiz şifre kullanıcı varlığını açığa çıkarmaz; workspace yetkisi yoksa veri gösterilmez; TR/EN değişimi girilen e-postayı korur.

### AUTH-02  Kayıt / Sign up

Route: /signup  •  Rol: Yeni Owner  •  PRD: FR-001,002,063

**Bileşen ve alanlar** — Yalnız e-posta (ADR-015 Amendment A2, e-posta-önce kayıt). Ad ve parola bu adımda **istenmez**; doğrulama sonrasında AUTH-03'te belirlenir. Dil formda sorulmaz: `locale`, F05 dil algılama ve yerelleştirilmiş rota altyapısından (ilk ziyarette Accept-Language, etkin `/tr`·`/en` rotası, açık kullanıcı tercihi; desteklenmeyen dilde `en`) otomatik doldurulur; form dışındaki mevcut dil seçici korunur. Gizlilik Bildirimi bağlantısı e-posta gönderilmeden önce görünür (bilgilendirme; onay kutusu değildir). Şartların kabulü ve isteğe bağlı pazarlama onayı AUTH-03'te alınır (ADR-015 Amendment A5): sahip 2026-12-07'de varsayılan olarak kapalı, sentetik test sürümleriyle çalışan mekanizmayı yasal incelemeden önce onayladı; yasal metinler ve kararlar yayın kapısı olarak açıktır. Belgeler yapılandırılmadan kayıt formu gösterilmez ("kayıt henüz açık değil"). Varsa davet bağlamı.

**Aksiyon ve akış** — Kayıt → doğrulama e-postası → AUTH-03 (hesap tamamlama); mevcut üyelik daveti varsa yetkili kabul akışına yönlenir.

**Validasyon / durumlar** — E-posta politikası (ASCII adres); tekrarlı kayıt için güvenli genel yanıt (bekleyen hesap için yeniden gönderim, bekleme süresi içinde); bağlantı gönderim hatasında tekrar dene. Locale kullanıcı girdisi değildir; ülke, fatura para birimi, veri bölgesi veya saat dilimi locale'den çıkarılmaz (saat dilimi UTC). I01-T02 doğrular: kayıt elle dil seçimi gerektirmez.

**Kabul kriteri** — Hesap doğrulanmadan talep gönderilmez; şartların sürümü kaydedilir; ücretli abonelik kendiliğinden başlamaz.

## 05 / Ekran spesifikasyonları  ·  03–04

### AUTH-03  Doğrulama ve hesap kurtarma

Route: /verify-email, /forgot-password, /reset-password  •  Rol: Hesap sahibi  •  PRD: FR-001,005

**Bileşen ve alanlar** — E-posta doğrulama ve hesap tamamlama: doğrulama bağlantısı `/{locale}/verify-email#token=…` biçimindedir (I01-T02 sahip kararı; token parça tanımlayıcıdadır, sunucuya, kayıtlara veya Referer başlığına ulaşmaz); sayfa tokenı okur, adres çubuğundan siler ve yalnızca bellekte tutar (GET yan etkisizdir). Kullanıcı **ad ve parola** belirler, şartları gösterilen sürümüyle kabul eder (zorunlu, işaretsiz başlar), isteğe bağlı ve ayrı pazarlama onayı verebilir, Gizlilik Bildirimi'ne bağlantı görür ve POST ile gönderir (VerifyEmailRequest; ADR-015 Amendment A5); yeniden gönder; parola sıfırlama e-postası, yeni parola ve doğrulama; MFA challenge (varsa).

**Aksiyon ve akış** — Geçerli token + ad + parola → hesap etkinleşir (oturum açılmaz) → giriş (I02)/onboarding; yeniden gönder bekleme süresi; geçersiz/süresi dolmuş/kullanılmış token için yeni bağlantı talep et; geçersiz parola tokenı tüketmez.

**Validasyon / durumlar** — Token süreli ve tek amaçlı; eski/kullanılmış bağlantı için güvenli hata; reset talebinde hesap varlığı ifşa edilmez; rate limit; MFA recovery destek yolu.

**Kabul kriteri** — Kullanılmış reset token yeniden çalışmaz; başarısız OTP girişleri sınırlanır; doğru doğrulama sonrasında güvenli yönlendirme yapılır.

### AUTH-04  Workspace onboarding ve seçim

Route: /onboarding, /workspaces  •  Rol: Owner / üyeler  •  PRD: FR-002–005,063

**Bileşen ve alanlar** — Ad, fatura ülkesi, para birimi önizlemesi, TR/EN, saat dilimi; mevcut workspaces listesi; ilk talep CTA ve örnek şablon.

**Aksiyon ve akış** — Workspace oluştur → Dashboard; üye daveti kabulü → doğru workspace; switcher ile değiştir, eski cache temizlenir; demo veri yalnız açıkça seçilirse.

**Validasyon / durumlar** — Ad, ülke ve timezone zorunlu; para birimi doğrulanmış fatura profiline göre; başarısız kayıtta taslak form korunur; tekrar istek çift workspace açmaz.

**Kabul kriteri** — Başka workspace verisi görünmez; seçilen saat dilimi sonraki talepte uygulanır; trial bilgisi açıkça gösterilir.

## 05 / Ekran spesifikasyonları  ·  05–06

### BUS-01  Dashboard

Route: /w/:wid/dashboard  •  Rol: O/A/M/V  •  PRD: FR-060,061,062

**Bileşen ve alanlar** — KPI: açık, alıcı bekleyen, inceleme bekleyen, geciken, tamamlanan; dönem filtresi; aksiyon kuyruğu, son aktivite, kullanım özeti; New Collection.

**Aksiyon ve akış** — KPI tıklaması ilgili filtreli listeye gider; inceleme satırı BUS-06/07; onboarding boş durumunda ilk talep ve örnek şablon; yenile.

**Validasyon / durumlar** — Yetkiye göre filtre; aktif durum ile inceleme/gecikme örtüşebilir; KPI birimi Collection, Reviews öğe sayısı ayrıca etiketli; hata durumunda son başarılı veri ve retry.

**Kabul kriteri** — KPI filtrelenen kapsamla tutarlı; Viewer yeni talep butonu görmez; boş workspace'te sıfırlar ve net ilk adım gösterilir.

### BUS-02  Collections listesi

Route: /w/:wid/collections  •  Rol: O/A/M/V  •  PRD: FR-020–026,061

**Bileşen ve alanlar** — Arama, durum, bekleyen taraf, gecikme, sorumlu, contact, batch, tarih filtreleri; tablo: ad, alıcı, kabul edilen/zorunlu, durum, son tarih, sorumlu, son aktivite; sayfalama.

**Aksiyon ve akış** — Yeni talep, detay, taslak düzenle, yetkili satırlarda hatırlat ve dışa aktar; çoklu seçimde yalnız uygun işlemleri göster; filtre URL'de kalır.

**Validasyon / durumlar** — Boş liste ile filtre sonucu yok ayrılır; toplu işlemde seçili/uygun adet ve neden; sunucu sayfalama; erişim kaybında satır kaldırılır; kısmi sonuç raporlanır.

**Kabul kriteri** — Liste yeniden yüklemede filtreyi korur; M sadece atanmış süreçleri görür; aynı isimli süreçler ID/contact ile ayırt edilir.

## 05 / Ekran spesifikasyonları  ·  07–08

### BUS-03  Collection Builder (tekli)

Route: /w/:wid/collections/new  •  Rol: O/A/M  •  PRD: FR-013–016,020,022–024,050–052

**Bileşen ve alanlar** — 4 adım: Başlangıç (boş/şablon, alıcı, başlık), Requirements (tür, açıklama, zorunluluk, limit, sıra), Delivery (son tarih, saat dilimi, alıcı dili, sorumlu, OTP, reminder), Review & Send (portal ve e-posta önizleme).

**Aksiyon ve akış** — Taslak otomatik kayıt ve açık Kaydet; ileri/geri; öğe ekle, çoğalt, sil, klavye ile sırala; şablon snapshot; son adımda gönder veya taslak bırak.

**Validasyon / durumlar** — Geçerli alıcı/e-posta, başlık ve en az bir zorunlu öğe; geçmiş son tarih engeli yeni gönderimde; link expiry ayrı; çifte tıklama engeli; quota ve güncel sürüm sunucuda tekrar denetlenir.

**Kabul kriteri** — Taslak alıcıya görünmez; adım değişiminde veri kaybolmaz; gönderme onayı tek Collection üretir; hata ilgili adıma ve alana yönlendirir.

### BUS-04  Toplu talep / Batch oluşturma

Route: /w/:wid/collections/batch/new  •  Rol: O/A/M  •  PRD: FR-011,016,021,022,063–065

**Bileşen ve alanlar** — Şablon; contact/grup çoklu seçimi; varsayılan son tarih, sorumlu, dil; alıcı bazında önizleme; tekrar eden e-posta uyarısı, kota hesabı.

**Aksiyon ve akış** — Seçim → doğrulama → gönderim önizleme → onay; arka plan job durumu; başarılı/başarısız satırlar; sadece başarısızları yeniden dene.

**Validasyon / durumlar** — Aynı contact tek seçim; mevcut benzer aktif talep uyarısı; kota yetmiyorsa tüm batch ön kontrolde durur veya kullanıcı kapsamı azaltır; runtime kısmi hata raporlanır.

**Kabul kriteri** — N geçerli alıcı N bağımsız süreç oluşturur; tekrar istek çift göndermez; hiçbir alıcı başka alıcının verisini göremez.

## 05 / Ekran spesifikasyonları  ·  09–10

### BUS-05  Collection Detail

Route: /w/:wid/collections/:id  •  Rol: O/A/M/V  •  PRD: FR-023–026,042–046,050–053,062

**Bileşen ve alanlar** — Başlık/alıcı/sorumlu, collection durumu ve gecikme/link etiketleri; kabul edilen zorunlu ilerleme; Requirements, Activity, Delivery/Access sekmeleri; öğe durumları, sürümler, ret gerekçesi.

**Aksiyon ve akış** — Review aç, hatırlat, link yeniden üret/iptal, due date düzenle, yetkili ise iptal/yeniden aç/override, ZIP dışa aktar; doğrulama diyalogları.

**Validasyon / durumlar** — Active değişiklikleri audit'li; kabul edilmiş öğe sessizce değişmez; Completed/Cancelled reminder kapalı; riskli aksiyon gerekçe ve yetki ister; eski veri conflict'te yenile.

**Kabul kriteri** — Tüm zorunlu öğeler kabul/istisna ise tamamlanır; portal linkinin iptali talebi iptal etmez; gecikme etiketi erişim süresinden bağımsızdır.

### BUS-06  Reviews kuyruğu

Route: /w/:wid/reviews  •  Rol: O/A/M; V salt okunur opsiyonel  •  PRD: FR-042,043,061

**Bileşen ve alanlar** — Öğe satırları: collection, contact, requirement, gönderim zamanı, tip, sürüm, sorumlu; yaş/sorumlu/collection filtreleri; sırala; tarama bekleyenler ayrı sayaç.

**Aksiyon ve akış** — İnceleme seç → BUS-07; sıradaki yetkili öğeye geç; liste konumunu koru; toplu kabul MVP dışı.

**Validasyon / durumlar** — Yalnız ReadyForReview karar kuyruğu; karantina ve tarama bekleyen ayrı durum; eş zamanlı karar verildiğinde listeyi güncelle.

**Kabul kriteri** — Tarama görmemiş dosya önizlenmez; M sadece yetkili koleksiyonu inceler; karar sonrası sayaç ve sıra doğru güncellenir.

## 05 / Ekran spesifikasyonları  ·  11–12

### BUS-07  Submission Review / Belge inceleme

Route: /w/:wid/reviews/:rid  •  Rol: O/A/M; V görüntüleme iznine bağlı  •  PRD: FR-041–045

**Bileşen ve alanlar** — Sol requirement, beklenen kriterler ve sürüm listesi; orta güvenli PDF/görsel önizleme veya yapılandırılmış bilgi; sağ karar paneli; indirme izni ve önceki kararlar.

**Aksiyon ve akış** — Kabul, gerekçeli ret, sonraki öğe; güvenli önizleme yoksa yetkili indirme; yeniden yüklenen sürümü seç; önceki sürüm salt okunur.

**Validasyon / durumlar** — Ret açıklaması zorunlu ve alıcıya açık; iç not varsa ayrı (P1); yalnız güncel ReadyForReview sürümünde karar; 409 conflict; scan hatasında engel.

**Kabul kriteri** — Eski sürüm yanlışlıkla kabul edilemez; kabul/ret audit ve alıcı durumu güncellenir; zararlı dosya hiçbir koşulda görüntülenmez.

### BUS-08  Batch Detail

Route: /w/:wid/batches/:id  •  Rol: O/A/M/V  •  PRD: FR-021,023,046,061

**Bileşen ve alanlar** — Batch adı, oluşturma job durumu, toplam/başarılı/başarısız, completion özeti; alıcı bazlı tablo ve filtre; hata raporu.

**Aksiyon ve akış** — Alt Collection aç, başarısız oluşturma satırlarını yetkili olarak yeniden dene, uygun taleplere hatırlat, izinli ZIP export.

**Validasyon / durumlar** — Farklı job sonuçları ayrılır: oluşturma hatası vs e-posta hatası; yalnız başarısız öğeler tekrar edilir; kota yeniden doğrulanır.

**Kabul kriteri** — Batch toplamları alt taleplerle tutarlı; kısmi başarısızlık gizlenmez; tekrar gönderim idempotent olur.

## 05 / Ekran spesifikasyonları  ·  13–14

### BUS-09  Contacts listesi ve detay

Route: /w/:wid/contacts, /contacts/:id  •  Rol: O/A/M; V izinli kapsam  •  PRD: FR-010,012,061

**Bileşen ve alanlar** — Ad/ünvan, kişi/kurum, e-posta, dil, grup, açık talepler; detayda iletişim bilgisi, bağlı collection'lar; arama, filtre, arşiv.

**Aksiyon ve akış** — Ekle/düzenle (drawer), gruba ekle, talep oluştur, yetkili arşiv; contact detayından geçmişe git.

**Validasyon / durumlar** — Ad ve e-posta zorunlu; benzer e-posta uyarısı (otomatik birleşim yok); arşiv aktif talepleri silmez; M contact düzenleme yetkisi ayrı kontrol.

**Kabul kriteri** — Contact değişikliği eski talebin alıcı adresini sessizce değiştirmez; cross-tenant veri yok; tarihsel ilişki korunur.

### BUS-10  CSV Import & Contact Groups

Route: /w/:wid/contacts/import, /contacts/groups  •  Rol: O/A/M  •  PRD: FR-011,012

**Bileşen ve alanlar** — CSV seçimi ve TR/EN örnek şablon, kolon eşleştirme, satır önizleme, duplicate politikası (atla/güncelle izinle), grup adı ve üye seçimi.

**Aksiyon ve akış** — Dosya seç → map → validate → import → sonuç; hatalı satır raporu; grup oluştur/düzenle, üye ekle/çıkar.

**Validasyon / durumlar** — Encoding/delimiter ve dosya limitleri; eksik e-posta satır hatası; formül enjeksiyonuna karşı export güvenliği; aynı satırın yeniden import davranışı açık.

**Kabul kriteri** — İçe aktarma önizlemesiz veri yazmaz; kısmi hatalar raporlanır; gruptan çıkarma mevcut talepleri etkilemez.

## 05 / Ekran spesifikasyonları  ·  15–16

### BUS-11  Templates Library

Route: /w/:wid/templates  •  Rol: O/A/M/V  •  PRD: FR-013–016

**Bileşen ve alanlar** — Kart/liste, arama, kategori/tür filtreleri (sektör opsiyonel), öğe sayısı, değişiklik tarihi; boş ve örnek şablonlar.

**Aksiyon ve akış** — Yeni, düzenle, çoğalt, arşivle, şablondan talep oluştur; Viewer salt okunur; hazır şablon kopyalanarak özelleştirilir.

**Validasyon / durumlar** — Arşivli şablon yeni seçimlerde varsayılan görünmez; aktif talep snapshot korunur; silme yerine arşiv öncelikli.

**Kabul kriteri** — Şablon güncellemesi eski Collection'ı değiştirmez; aynı şablon tekli/batch kullanılabilir.

### BUS-12  Template Builder

Route: /w/:wid/templates/:id/edit  •  Rol: O/A/M  •  PRD: FR-013–016

**Bileşen ve alanlar** — Başlık, açıklama, alıcıya gösterilen içerik; requirement editörü; File, ShortText, LongText, Number, Date, SingleChoice; required, format/limit, min/max, seçenekler ve sıra; canlı portal önizleme.

**Aksiyon ve akış** — Öğe ekle/çoğalt/sil/taşı, taslak kaydet, şablon yayımla, önizle TR/EN UI; kopyala ve çık; kaydetmeden ayrılma uyarısı.

**Validasyon / durumlar** — Boş/tekrarlı seçenek engeli; min≤max; dosya limitleri platform sınırını aşamaz; en az bir zorunlu öğe önerilen P0 kural; silme onayı.

**Kabul kriteri** — Her tür alan önizlemede doğru render; klavye ile reorder; snapshot şablon dilini ve kısıtları korur; koşullu mantık P1.

**Owner decisions O-T02-7 (2026-12-12; T02 evidence §4)** — D1: no "Category (optional)" field and no template categorization (no API or data-model extension). D2: requirement cards carry no "Pending" or other collection-fulfilment badge. D3: accessible reordering with stable field keys and contiguous positions, operable by keyboard and touch, focus preserved; drag-and-drop optional and never the only mechanism. The Figma frame `2:1451` is read with these decisions applied; it is not modified.

## 05 / Ekran spesifikasyonları  ·  17–18

### BUS-13  Automation & Reminder Policies

Route: /w/:wid/automation  •  Rol: O/A/M; V salt okunur  •  PRD: FR-050–055

**Bileşen ve alanlar** — Policy listesi veya Collection bazlı kural: varsayılan -3/0/+3 gün, gönderim saati, timezone, açık/kapalı, mesaj önizleme; sonraki uygun zaman.

**Aksiyon ve akış** — Kural düzenle, test önizleme, collection için duraklat/manuel hatırlat; varsayılan ayarı değiştir (mevcut override açıkça belirtilir).

**Validasyon / durumlar** — Son tarih/link geçerliliği ve aktif durum denetlenir; aynı slot tekrarlanmaz; review bekleyenler hariç; spam/rate limit; boş uygun öğe ise gönderim engellenir.

**Kabul kriteri** — Completed/Cancelled hiçbir otomatik reminder almaz; yalnız eksik/reddedilen zorunlu öğeler özetlenir; P1 recurring collection ayrı.

### BUS-14  Activity / Delivery Log

Route: /w/:wid/activity  •  Rol: O/A; M/V yetkili kapsam  •  PRD: FR-054,055,062

**Bileşen ve alanlar** — Zaman, aktör (maskeli gerektiğinde), eylem, nesne, sonuç; tip/tarih/collection filtreleri; Delivery durumları queued/sent/delivered/failed (sağlayıcı desteklerse).

**Aksiyon ve akış** — Olay detayını aç, ilgili nesneye git; uygun başarısız bildirimi yeniden dene; yetkili audit export varsa yalnız metadata.

**Validasyon / durumlar** — Sent ile delivered ayrı; sağlayıcı sinyali yoksa bilinmiyor; token, belge içeriği ve hassas payload yok; read-only audit.

**Kabul kriteri** — Aktivite sonradan değiştirilemez; yetki dışı nesne linki açılmaz; retry çift bildirim oluşturmaz.

## 05 / Ekran spesifikasyonları  ·  19–20

### BUS-15  Exports & Downloads

Route: /w/:wid/exports veya detay drawer  •  Rol: O/A/M; V indirme izniyle  •  PRD: FR-045,046,062

**Bileşen ve alanlar** — Export talep özeti (kapsam, dosya sayısı, seçenek), job listesi queued/processing/ready/failed/expired; oluşturma ve son kullanım zamanı.

**Aksiyon ve akış** — Collection/batch seçiminden ZIP iste, işlem tamamlanınca indir, süresi dolduysa yeniden üret; job hatasında retry; işlem kaydı.

**Validasyon / durumlar** — Yalnız taraması geçmiş ve kapsamda yetkili dosyalar; diğerleri hariç tutulduğunda rapor; her linkte yetki yeniden kontrol; süreli URL.

**Kabul kriteri** — Export job çift tetiklenmez; yetkisi kaldırılan kişi yeni link alamaz; ZIP klasörleri güvenli isimlendirilir.

### BUS-16  Team & Invitations

Route: /w/:wid/team  •  Rol: O/A; M/V kendi profil  •  PRD: FR-003–005

**Bileşen ve alanlar** — Üye adı/e-posta, role, durum, davet son tarihi; kullanıcı kotası; rol açıklamaları; Owner ayrı işaretli.

**Aksiyon ve akış** — Davet, tekrar gönder, iptal, rol değiştir, üye çıkar; Owner transfer ayrı doğrulamalı prosedür; yetki değişikliğinde uyarı.

**Validasyon / durumlar** — Admin Owner rolünü değiştiremez; son Owner kaldırılamaz; rol/kota sunucuda; geçersiz davet ve expired durumu; hassas işlemlerde yeniden doğrulama.

**Kabul kriteri** — İptal edilen davet kullanılamaz; kaldırılan üye yeni istekte reddedilir; değişiklik audit'te görünür.

## 05 / Ekran spesifikasyonları  ·  21–22

### BUS-17  Workspace / Profile / Security Settings

Route: /w/:wid/settings, /account  •  Rol: O/A; tüm üyeler kendi profil  •  PRD: FR-002–005,036,062

**Bileşen ve alanlar** — Workspace adı, locale, timezone, varsayılan recipient dili, reminder/OTP tercihleri; kişisel profil, parola, MFA, oturumlar; kullanıcı tercihleri.

**Aksiyon ve akış** — Değişiklik kaydet, oturum iptal, MFA kur/kaldır (ek doğrulama), profil dili değiştir; workspace değişikliklerinin yeni taleplere etkisini açıkla.

**Validasyon / durumlar** — Fatura ülkesini burada serbest değiştirme (billing akışı); timezone geçerli; OTP hassas istekte kapatılamazsa politika açıklaması; ayar kaydı için yetki.

**Kabul kriteri** — Dil değişimi kullanıcı içeriğini çevirmediğini gösterir; yeni timezone mevcut tarihleri yanlış kaydırmaz; MFA recovery yolu bulunur.

### BUS-18  Billing & Usage

Route: /w/:wid/billing  •  Rol: Owner; Admin kullanım görüntüleme  •  PRD: FR-063–065

**Bileşen ve alanlar** — Plan, trial bitişi, açık talep/üye/depolama sayaçları, bölge/para birimi, tahsilat durumu, fatura geçmişi, fiyat karşılaştırma.

**Aksiyon ve akış** — Plan seç, checkout sağlayıcısına geç, dönüşte durumu kontrol et; ödeme yöntemi/fatura bağlantısı, iptal, yükseltme; limitte uygun CTA.

**Validasyon / durumlar** — Fiyat fatura ülkesiyle; vergiler checkout öncesi açıklanır; ödeme bekleniyor/başarısız/grace; webhook doğrulanmadan ücretli plan aktif gösterilmez.

**Kabul kriteri** — Kota dolunca yeni talep engellenir fakat açık teslimler tanımlı politika ile sürer; TR/EN, TL/USD gösterimi; ödeme tekrarı çift abonelik açmaz.

## 05 / Ekran spesifikasyonları  ·  23–24

### BUS-19  Retention & Data Requests

Route: /w/:wid/settings/data  •  Rol: O; A özel yetki  •  PRD: FR-062, NFR-07,10; BR-08

**Bileşen ve alanlar** — Saklama politikası, kapanıştan itibaren süre, silinme tarihi, export/erasure talebi, job durumları, yasal saklama engeli bilgisi; gizlilik ve destek bağlantısı.

**Aksiyon ve akış** — Politika değişikliği önizleme (etkilenen kapsam), yetkili silme talep et, yeniden doğrula/gerekçe gir, durum takip et; workspace kapanışı ayrı onay.

**Validasyon / durumlar** — Süre hukuki onaylı aralık; geri alınamaz işlemler açık onay; aktif hukuki engel varsa blok; tamamlandı ancak yedek temizliği bekliyor ayrı gösterim.

**Kabul kriteri** — Silme hemen başarı gibi gösterilmez; audit metadata politika kapsamında korunur; yetkisiz kullanıcı işlem başlatamaz.

### BUS-20  Help & Support

Route: /w/:wid/help  •  Rol: O/A/M/V  •  PRD: NFR-08,10; UX önerisi

**Bileşen ve alanlar** — Yardım makaleleri, destek formu, kategori, açıklama, işlem referansı, sistem durum bağlantısı; hassas dosya eklememe uyarısı.

**Aksiyon ve akış** — Makale ara, destek talebi gönder, sonuç referansını gör; bağlantı sorunu için alternatif yardım kanalı.

**Validasyon / durumlar** — İçerikte token, belge, kimlik numarası istenmez; alan limitleri; başarısız gönderimde form korunur; ekran erişimi yetkili kapsamda.

**Kabul kriteri** — Destek ekibine varsayılan dosya erişimi verilmez; kullanıcı takip referansı alır; help linkleri TR/EN çalışır.

## 05 / Ekran spesifikasyonları  ·  25–26

### REC-01  Davet açılışı ve OTP

Route: /r/:opaqueToken (bootstrap)  •  Rol: Recipient  •  PRD: FR-030,032,036,050

**Bileşen ve alanlar** — Kurum adı, güvenli işlem açıklaması, dil; OTP gerekiyorsa maskeli e-posta ve kod, yeniden gönder; geçersiz link için genel güvenli ekran.

**Aksiyon ve akış** — Token geçerli → gerektiğinde OTP → scope'lu oturum → REC-02; token URL'den temizlenir; süresi doldu/iptal edildi ise gönderene yeni link isteme bilgisi.

**Validasyon / durumlar** — Kapsam, expiry, revoke, brute force limit; doğrulamadan önce hassas başlık/öğe gösterilmez; e-posta adresi değiştirme yok; token loglanmaz.

**Kabul kriteri** — Yanlış link başka collection bilgisi sızdırmaz; OTP tekrar deneme sınırlı; geçerli kullanıcı hesap açmadan devam eder.

### REC-02  Talep özeti / Checklist

Route: /r/request  •  Rol: Recipient  •  PRD: FR-030–035,052

**Bileşen ve alanlar** — Kurum adı, başlık/açıklama, son tarih, aydınlatma metni, zorunlu ve isteğe bağlı kartlar, ilerleme, öğe durumları, mobil CTA; dil değişimi.

**Aksiyon ve akış** — Bekleyen/reddedilen öğeyi aç; kabul edilmiş öğeyi salt okunur gör; devam et; isteğe bağlı öğeleri ayrı seç; yardım için talep eden kurum bilgisi.

**Validasyon / durumlar** — Yalnız ilgili Collection; gecikmiş ama geçerli link ile teslim mümkün; Completed/Cancelled durumu salt okunur veya güvenli kapanış ekranı; bağlantı hatasında retry.

**Kabul kriteri** — Her kartın sonraki aksiyonu anlaşılır; zorunlu öğe eksikken teslim tamamlandı yazmaz; inceleme bekliyor ve kabul ayrı.

## 05 / Ekran spesifikasyonları  ·  27–28

### REC-03  Dosya yükleme ve yeniden yükleme

Route: /r/request/item/:id/upload  •  Rol: Recipient  •  PRD: FR-031–035,040–044

**Bileşen ve alanlar** — Talep açıklaması, format/limit ve dosya adedi; telefon kamera/dosya seçici, dosya listesi, boyut/ilerleme, kaldır/yeniden dene, Gönder.

**Aksiyon ve akış** — Seç → istemci ön kontrol → upload session → aktarım → teslimi kaydet → tarama durumu; ret nedeni görünür, yeni sürüm yükle; çoklu dosya tek yanıt kapsamında.

**Validasyon / durumlar** — Sunucu allowlist ve kota; bağlantı koparsa yalnız başarısız dosyayı retry; tarama bekleyen dosya indirilemez; 413/415/429 açıklaması; erişim sona ererse güvenli hata.

**Kabul kriteri** — Aynı finalize çift kayıt oluşturmaz; tarama başarısı sonrası ReadyForReview; karantina mesajı teknik ayrıntı sızdırmaz ve yeniden yükleme yolu sunar.

### REC-04  Bilgi alanı yanıtı

Route: /r/request/item/:id/answer  •  Rol: Recipient  •  PRD: FR-014,034,035,043

**Bileşen ve alanlar** — Kısa/uzun metin, sayısal alan, tarih seçici, tek seçim; açıklama, zorunluluk, örnek format, mevcut yanıt ve varsa ret gerekçesi.

**Aksiyon ve akış** — Yanıt yaz/seç, kaydet ve gönder; alındı → inceleme; reddedilirse düzenle ve yeni sürüm; checklist'e dön.

**Validasyon / durumlar** — Tür ve uzunluk/aralık/seçenek kısıtları sunucuda; yerel tarih/sayı biçimi; boş zorunlu alan; ağ hatasında girilen veri oturum RAM'inde korunur.

**Kabul kriteri** — Yanıt kaydedildiğinde tekrar açışta doğru görünür; kabul edilmiş içerik değiştirilmez; hassas veriler tarayıcı kalıcı depolamasına yazılmaz.

## 05 / Ekran spesifikasyonları  ·  29–30

### REC-05  Teslim özeti, dönüş ve kapanış

Route: /r/request/summary  •  Rol: Recipient  •  PRD: FR-023–026,035,043,053

**Bileşen ve alanlar** — Teslim edilen / bekleyen / reddedilen / kabul edilen öğeler; son güncelleme; sonraki adım, kurum ile iletişim; tamamlanmış veya iptal durumunda uygun metin.

**Aksiyon ve akış** — Eksiklere dön, tekrar gönderim için retli öğeyi aç, sekmeyi kapat; geçerli davetle kaldığı yerden devam; tüm zorunlular gönderildiyse inceleme bekleniyor mesajı.

**Validasyon / durumlar** — Gönderim tamamlandı ≠ işletme kabul etti; optional öğe durumu ayrı; revoke/expiry durumunda detay gösterme; tamamlanmamış upload için uyarı.

**Kabul kriteri** — Tüm zorunlu öğeler onaylanınca Completed metni; ret varsa düzeltme çağrısı; aynı link tekrar açıldığında güncel durum görünür.

### ADM-01  Platform operasyon dashboard

Route: /ops/dashboard  •  Rol: Platform Ops/Admin  •  PRD: NFR-01,05,08; PRD 4.1

**Bileşen ve alanlar** — Workspace sayısı, trial/paid, job backlog, scan hata oranı, e-posta teslimat özeti, incident/alert; yalnız aggregate metadata.

**Aksiyon ve akış** — Filtre, job ve incident detayına git; alarm eşiklerini yetkili ayarla; hassas metrikler maskeli.

**Validasyon / durumlar** — Ayrı ops oturumu/MFA; sağlık verisi müşteri dosyası içermez; veri gecikmesi açık; sistem arızasında son güncelleme.

**Kabul kriteri** — Ops paneli işletme paneliyle ayrı yetki alanında; metrikler dosya içeriği veya token göstermez.

## 05 / Ekran spesifikasyonları  ·  31–32

### ADM-02  Workspace & Subscription operasyonu

Route: /ops/workspaces, /ops/subscriptions  •  Rol: Platform Support / Billing Ops  •  PRD: FR-063–065, NFR-08; PRD 4.1

**Bileşen ve alanlar** — Workspace ID, plan, ülke, durum, kullanım, ödeme referansı (maskeli), hesap sağlığı; arama ve filtre; abonelik geçmişi.

**Aksiyon ve akış** — Kayıt aç, sağlayıcı durumunu karşılaştır, destek talebini ilişkilendir; yetkili suspend/restore işlemi gerekçe ve onay ile; kullanım mutabakatı.

**Validasyon / durumlar** — Belge içeriği veya alıcı listesi görünmez; rol bazlı ödeme aksiyonu; manuel fiyat/ödeme değişikliği kısıtlı; etkisi açık gösterilir.

**Kabul kriteri** — Suspend işlemi audit edilir ve tanımlı erişim politikasını uygular; support, ödeme kaydını değiştiremez.

### ADM-03  Job Queue & Incident Management

Route: /ops/jobs, /ops/incidents  •  Rol: Platform Ops/Security  •  PRD: FR-041,046,054, NFR-08,09

**Bileşen ve alanlar** — Job türü scan/email/export/deletion, masked ID, attempt, durum, zaman, hata sınıfı; incident severity, sorumlu, çözüm notu.

**Aksiyon ve akış** — Filtre, güvenli retry, incident aç/kapat, runbook bağlantısı; zararlı dosya durumu metadata olarak; hata düzeltme izlenir.

**Validasyon / durumlar** — Payload ve token görünmez; retry idempotent; quarantine release UI yok; deletion tekrarında kapsam doğrulanır; kritik işlemler ayrı izin.

**Kabul kriteri** — Yetkisiz kullanıcı retry yapamaz; scan başarısızlığı bypass edilemez; incident geçmişi kayıt altındadır.

## 05 / Ekran spesifikasyonları  ·  33–33

### ADM-04  Abuse, Privacy & Admin Audit

Route: /ops/security, /ops/audit  •  Rol: Platform Security / Privacy  •  PRD: FR-062, NFR-07,10; BR-08,09

**Bileşen ve alanlar** — Şüpheli gönderim/limit, abuse vaka listesi, silme talebi durumları, ops audit; actor, reason, scope, tarih; müşteri içeriği yok.

**Aksiyon ve akış** — İncele, gönderimi sınırlama/suspend önerisi, destek vaka referansı, onaylı privacy job durumunu takip; audit filtrele.

**Validasyon / durumlar** — İçeriksiz operasyon varsayılan; istisnai erişim MVP'de yok (ayrı prosedür gerekir); role separation, MFA, gerekçe; legal hold yetkisi sınırlı.

**Kabul kriteri** — Admin hiçbir müşteri dosyasını rutin olarak açamaz; abuse eylemleri ve privacy işlemleri izlenir; denetim kaydı değiştirilemez.

## 06 / Düşük sadakatli ekran şemaları

### BUS-03 — Collection Builder (desktop)

```text
Workspace  /  Collections  /  New collection        [Taslak kaydedildi]
1 Başlangıç  →  2 Gereksinimler  →  3 Gönderim  →  4 Önizle
SOL / Adım içeriği                        SAĞ / Canlı alıcı önizlemesi
Alıcı / şablon / başlık                     Kurum adı · Talep başlığı
[+ Belge] [+ Bilgi]                           □ İstenen belge · zorunlu
Öğe kartı: başlık | açıklama | tip         □ Bilgi alanı · isteğe bağlı
[Geri]  [Taslak kaydet]                               [İleri / Gönder]
```

### BUS-07 — İnceleme (desktop)

```text
Collection / Requirement                                    3 / 12
SOL: kriterler ve sürümler | ORTA: güvenli önizleme | SAĞ: karar
v2 · güncel                         PDF / bilgi                         [Kabul et]
v1 · önceki karar                 Sayfa / zoom                       [Reddet]
Ret seçilirse: alıcıya gösterilen zorunlu gerekçe → [Reddet ve bildir]
[Önceki]                                                                 [Sonraki]
```

Şemalar düzenlenebilir kavramsal wireframe’lerdir; görünüş/marka renkleri kesinleşmemiştir. Dar ekranda üç panel sekme veya ardışık görünüm olur.

## 07 / Alıcı ekranı — mobile-first

```text
Kurum adı                                      [TR / EN]
Belge talebiniz   •   Son tarih: 30 Kasım
Bilgilendirme ve güvenli bağlantı açıklaması
Teslim: 2/3 zorunlu   |   Kabul: 1/3
✓ Kimlik belgesi                         Kabul edildi
◷ Başvuru formu                 İnceleme bekliyor
! Adres belgesi                       Düzeltme gerekli
  Açıklama: Lütfen güncel belgeyi yükleyin.
  [Dosya seç]   [Kamerayı kullan]
  PDF, JPG, PNG • Örnek limit 25 MB
İsteğe bağlı belgeler (0/1)     [Göster]
[Teslim özetini gör]
Yardım için talep eden işletmeyle iletişime geçin.
```

### Mobil davranışlar

Tek sütun; dosya seçimi yerel işletim sistemi picker ile. Kamera seçeneği platform izin veriyorsa. HEIC gibi desteklenmeyen formatlar açıklanır; dönüşüm P1 önerisidir. İlerleme canlı ama ekran okuyucu için kesintisiz değil, anlamlı aralıklarla duyurulur. Başarılı öğeler tekrar yüklenmez; yalnız ilgili başarısız dosya yeniden denenir. Dosyanın gerçekten kaydedildiği sunucu yanıtıyla doğrulanır.

**Mikro metin** — “Dosyanız alındı, güvenlik kontrolü yapılıyor.” / “Your file has been received and is being checked.”

**Tamamlanma** — “Belgelerinizi gönderdiniz. İşletmenin incelemesi bekleniyor.”; ancak kabul sonrası “Talebiniz tamamlandı.”

## 08 / Bileşenler ve responsive kurallar

| Bileşen | Tasarım davranışı |
| --- | --- |
| App shell | Desktop ≥1200px: 240px sidebar; 768–1199px: daraltılabilir; <768px: drawer. 320px genişlikte içerik yeniden akar. |
| Tablo | Server pagination; kolonlar önem sırasına göre gizlenir, küçük ekranda kart; sıralama/filtre açık. |
| Form | Her alan etiketi, yardımcı metin, hata; zorunlu işaret + açıklama; submit sırasında tekrar tıklama engeli. |
| Requirement card | Tip, başlık, açıklama, required, limit, durum, sonraki eylem; durum geçmişi yetkili kişilerde. |
| Dialog / drawer | Başlık, güvenli varsayılan, iptal; klavye odağı yönetilir; geri alınamaz işlem gerekçe ve ikinci onay. |
| Toast / banner | Geçici başarı toast; kalıcı işlem hatası inline/banner; kritik bilgi yalnız toast ile verilmez. |
| Upload | Progress, cancel (mümkünse), retry, server finalize, scan state; bağlantı kopması açık. |
| Skeleton / empty | İskelet ilk yüklemede; boş veri, sonuç yok, yetki yok ve hata birbirinden ayrılır. |

### Tasarım sistemi başlangıç önerisi

8 px ana grid; 4 px alt birim. Gövde 14–16 px; başlık 20–28 px. Ana CTA için tek marka tonu; semantic success/warning/error renkleri. Mobil hedefler tercihen 44×44 CSS px; WCAG 2.2 AA minimum ve istisnaları ayrıca denetlenir. TR metin uzaması ve %200 zoom desteklenir.

Erişilebilirlik: mantıklı heading, form-label ilişkisi, erişilebilir ad, visible focus, klavye sırası, skip link, canlı durum duyurusu, 4.5:1 normal metin kontrast hedefi; drag-and-drop için butonlu alternatif. Kaynak: PRD NFR-06; W3C WCAG 2.2 (https://www.w3.org/TR/WCAG22/).

## 09 / Ortak hata, yetki ve lokalizasyon

| Durum | TR örneği / sistem davranışı |
| --- | --- |
| 401 / oturum | Oturumunuz sona erdi. Tekrar giriş yapın. (Recipient: linki yeniden aç veya gönderene ulaş.) |
| 403/404 | Bu kaynağa erişemiyorsunuz veya artık mevcut değil. Hassas ID/metadata gösterme. |
| 409 / conflict | Bu kayıt değiştirildi. Güncel bilgileri yükleyip işleminizi tekrar deneyin. Taslağı güvenle koru. |
| 413 / 415 | Dosya boyut sınırını aşıyor / Bu dosya türü desteklenmiyor. Kabul edilen formatı göster. |
| 429 | Çok fazla işlem yapıldı. Yeniden deneme süresini varsa göster. |
| 5xx / offline | İşlem tamamlanamadı. Durumu kontrol et ve tekrar dene; başarıyı varsayma. |
| Quota | Yeni talep limitine ulaştınız. Mevcut taleplerin durumunu ve Owner plan yolunu göster. |
| Partial | Bazı işlemler tamamlandı. Başarılı ve başarısız adetleri ayrı göster; tekrar deneme kapsamı açık. |

**Güvenlik ve gizlilik** — Yetkisiz dosya önizleme yok; arama ve export kapsamı aynı yetkiyi kullanır; UI gizleme tek başına güvenlik değil. Link/token, kişi e-postası, dosya adı veya içerik analitiğe gönderilmez. OTP ve aydınlatma ayrı adımlar; aydınlatma, açık rıza olarak sunulmaz.

**TR/EN** — Kullanıcının seçtiği UI dili, işletmenin girdiği şablon içeriğini çevirmediği açık. TR 30.11.2026 ve EN locale biçimi; saat dilimi yanında gösterilir. Para birimi fatura profiline göre; tutarlar lokalize. Mail dili alıcı tercihinden gelir. UI metinleri resource key ile tutulur.

## 10 / Requirement alan sözlüğü ve quota

| Tip | Alanlar / kurallar |
| --- | --- |
| File | Başlık, açıklama, required, izinli uzantılar, dosya/adet limitleri; PRD örnek 25 MB, PDF/PNG/JPG/DOCX/XLSX/CSV. Sunucu kontrolü kesin. |
| ShortText | Başlık, hint, required, min/max uzunluk; boşluk normalizasyon politikası. |
| LongText | Aynı kurallar; çok satırlı, karakter sayacı. |
| Number | Min/max, ondalık kabulü; yerel virgül/nokta ayrımı; saklama normalize. |
| Date | Min/max tarih, yerel görünüm; tarih-only değerinde timezone kayması yok. |
| SingleChoice | En az iki benzersiz seçenek önerisi; stabil option ID; sadece tek seçim. |

### Plan ekranı başlangıç hipotezi

| Plan | TR / ay | Global / ay | Aktif / Üye / GB |
| --- | --- | --- | --- |
| Starter | 399 TL | $19 | 15 / 1 / 5 |
| Professional | 999 TL | $49 | 75 / 3 / 25 |
| Business | 2.490 TL | $99 | 250 / 10 / 100 |

14 günlük trial; PRD fiyat/limit hipotezleri. Owner ödeme yönetir; alıcı ödemez. Vergi, yıllık indirim, storage rezervi ve grace süresi karar bekliyor. Draft sayımı ve kota rezervasyonu test edilmelidir; öneri aktif gönderilmiş süreçlerin sayılması, kapanınca kotanın serbest kalmasıdır.

**Dosya türleri** — Kullanıcıya izin listesi gösterilir; içerik türü güvenliği tarama hattında doğrulanır. Birden çok dosyanın tamamı temizlenmeden ilgili gönderim review-ready olmaz (öneri).

## 11 / Kullanılabilirlik ve test matrisi

| Test / PRD izi | Başarı kriteri |
| --- | --- |
| UX-T01 / G-01, AT-01 | 5–8 moderasyonlu testte ilk talep akışı; hedef medyan ≤3 dk; hata ve yardım sayısı kaydedilir. |
| UX-T02 / G-02, AT-03 | iOS Safari ve Android Chrome: geçerli linkten ilk dosya yükleme ≤90 sn hedefi; yavaş ağ ayrıca. |
| UX-T03 / AT-02,10 | 50 alıcı batch; quota engeli, kısmi hata, yalnız başarısız retry; çift gönderim yok. |
| UX-T04 / AT-04,05,14 | Karantina, tenant izolasyonu ve yetki kaybı; önizleme/indirme/metadata sızıntısı yok. |
| UX-T05 / AT-06,08 | Ret gerekçesi, eski sürüm çakışması ve yeniden yükleme; zorunlular kabul olunca kapanış. |
| UX-T06 / AT-07,09 | Review bekleyen ve tamamlanan öğelere reminder yok; expiry/revoke sonrası yeni teslim yok. |
| UX-T07 / AT-11 | TR/EN uçtan uca, uzun metin, tarih, sayı, para birimi; içerik otomatik çevrilmez. |
| UX-T08 / NFR-06 | Klavye ile tüm işlemler, ekran okuyucu, %200 zoom, 320 px reflow; WCAG AA denetimi. |
| UX-T09 / AT-12,13 | Export expiry, silme job statüsü, yedek temizliği; geri yükleme testinde durumlar tutarlı. |

**Ölçüm** — workspace_created → collection_created → collection_sent → recipient_link_opened → submission_uploaded → requirement_accepted → collection_completed. Funnel ayrı TR/global ve cihaz türü; PII içermeyen ID. North Star: aylık tamamlanan Collection. Hedefler pilotta doğrulanır.

## 12 / Tasarım teslimi ve açık kararlar

| Karar | Öneri / doğrulama |
| --- | --- |
| UX-D01 / PRD D-04 | OTP hassas taleplerde zorunlu, diğerlerinde konfigürasyon; security review. |
| UX-D02 / D-08 | 25 MB; izinli formatlar ve multi-file adet; pilot kullanımında doğrula. |
| UX-D03 / D-03 | Retention süresi, legal hold ve backup temizliği; hukuk onayı. |
| UX-D04 / D-07 | Kota sayımı, batch rezervasyonu, storage ve grace; commercial review. |
| UX-D05 / D-11 | Yeniden açma/override, iptal ve gerekçe sınırları; Owner/Admin, security review. |
| UX-D06 | Bir zorunlu öğe şartı, review-first auto-complete, gönderim dili ve taslak autosave; product review. |
| UX-D07 | Viewer preview/download ve Member contact kapsamı; permission matrisi onayı. **Contacts kısmı karara bağlandı (owner, 2026-12-10, C01):** contact dizini yetkili workspace içinde ortaktır; Owner, Admin ve Member okur ve yazar, Viewer yalnızca okur; hiçbir rol hard delete yapamaz (`docs/evidence/C01.md` §4). Viewer preview/download, collection ataması ve diğer kaynak yetkileri açık kalır; bu model başka modüllere genellenmez. |
| UX-D08 | Public landing page görsel tasarım ayrı; checkout/fatura sağlayıcısı, fiyat ve marka onayı bekleniyor. |
| UX-D09 | Ops/Security UI minimum mu runbook mu; erişim denetimi ve görev ayrımı. |

### Figma ve geliştirme teslim sırası

1. Design tokens, component variants, navigation shell, AUTH. 2. Contacts + Template Builder. 3. Collection Builder + list/detail/batch. 4. Recipient mobile ve review. 5. Automation, export, billing/settings. 6. Ops, empty/error state, erişilebilirlik ve pilot. Her tasarım frame adı ekran ID’si ile başlar; her story PRD FR/AT ve UX ID’ye bağlanır.

**Definition of Ready** — Akış, alanlar, yetkiler, yükleme/boş/hata durumları, TR/EN metinleri, acceptance ve güvenlik bağımlılıkları tanımlı; PO ve security tarafından ilgili açık kararlar onaylı.

**Definition of Done** — PRD ve UX kriterleri geçildi; responsive ve klavye testi; tenant/permission testleri; olay ölçümü; prod demo ve destek metinleri hazır. Bu belge prototip testinin veya uygulama güvenlik testinin yerine geçmez.
