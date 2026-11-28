# DocRelay — Product Requirements Document (PRD)

**Versiyon:** 0.1 (ilk kapsamlı taslak)  
**Tarih:** 13 Kasım 2026  
**Durum:** Discovery / Geliştirme öncesi değerlendirme  
**Ürün tipi:** Horizontal B2B SaaS — Universal Document Collection & Automation  
**Öncelikli pazarlar:** Türkiye ve global (eş zamanlı)  
**Belge sahibi:** Ürün ekibi (taslak)

> **Tek cümlelik ürün vaadi:** İşletmelerin müşterilerinden, çalışanlarından, tedarikçilerinden ve iş ortaklarından belge ve bilgi toplamasını; eksikleri izlemesini, hatırlatmaları otomatikleştirmesini ve süreci güvenli biçimde tamamlamasını sağlayan web platformu.

**Karar notu:** “DocRelay” şimdilik çalışma adıdır. Ticari marka ve alan adı uygunluğu lansman öncesinde ayrıca kontrol edilecektir. Bu PRD hukuki uygunluk veya teknik güvenlik sertifikası değildir.

## 1. Yönetici özeti

DocRelay, belgelerin e-posta, mesajlaşma ve farklı paylaşım kanalları arasında dağılması nedeniyle oluşan operasyonel yükü azaltmayı hedefler. İşletme bir **Collection** (belge/bilgi toplama süreci) oluşturur; gerekli öğeleri ve alıcıyı belirler; alıcı hesap açmadan güvenli bir bağlantı üzerinden yanıt verir. Sistem her öğenin durumunu takip eder, eksikler için politikaya uygun hatırlatmalar gönderir, inceleme ve yeniden talep işlemlerini destekler. Tamamlanan süreç yetkili kullanıcı tarafından dışa aktarılır veya saklama politikasına göre sonlandırılır.

Ürün sektör bağımsızdır; muhasebe, hukuk, İK, sigorta, gayrimenkul, tedarikçi yönetimi, eğitim ve diğer belge yoğun işlerde aynı çekirdek kullanılır. Sektöre özgü deneyim farklı kod tabanlarıyla değil, isteğe bağlı şablonlarla sunulur.

**Kesinleşmiş kararlar:** B2B multi-tenant web SaaS; TR/EN; Türkiye için TL ve global için USD fiyat listesi; mobil uyumlu alıcı deneyimi; native mobil uygulama ilk sürüm dışında; tek ürün/tek kod tabanı; hızlı, düşük sürtünmeli kurulum.

**Henüz doğrulanacak hipotezler:** Müşterilerin ödemeye istekliliği, limit ve fiyat seviyeleri, en çok kullanılan belge türleri, hatırlatma sıklığı, veri saklama beklentileri ve global pazarda ilk satış kanalları.

## 2. Problem ve fırsat tanımı

### 2.1 Problemler

1. Talep edilen evrak listesi e-posta ve mesajlarda kaybolur; işletme “ne istendi / ne geldi / ne eksik” bilgisini elle tutar.
2. Aynı alıcıya tekrarlayan hatırlatmalar gönderilir; geç gelen belgeler işi geciktirir.
3. Gelen dosyaların doğru kişi, işlem ve belge türü ile eşleştirilmesi zaman alır.
4. Yanlış, eksik veya okunaksız belge yeniden istenirken neden reddedildiği karışır.
5. Alıcıların yeni bir uygulamaya kaydolması veya karmaşık portalları kullanması tamamlanma oranını düşürebilir.
6. Hassas belgelerin birden fazla kanala dağılması yetkisiz erişim ve veri saklama riskini artırır.

### 2.2 Jobs To Be Done

- **Talep eden:** “Belgeleri bir kez tanımlayıp uygun kişilere göndermek, kimleri tekrar aramam gerektiğini sürekli kontrol etmemek istiyorum.”
- **Belge gönderen:** “Benden ne istendiğini açıkça görmek, telefonumdan yüklemek ve işi tamamlayıp tamamlamadığımı bilmek istiyorum.”
- **Yönetici:** “Ekibin hangi dosyalarda tıkandığını, hangi taleplerin geciktiğini ve bilgilerin kimlerce işlendiğini izlemek istiyorum.”

### 2.3 Konumlandırma

DocRelay bir bulut sürücüsü, tam kapsamlı DMS, CRM, e-imza altyapısı, muhasebe yazılımı veya proje yönetimi aracı **değildir**. Bunlarla birlikte kullanılabilecek, belge ve bilgi **talep–toplama–kontrol–tamamlama** sürecine odaklanır.

## 3. Ürün hedefleri, başarı ölçütleri ve kapsam dışı alanlar

### 3.1 Ürün hedefleri

| ID | Hedef | İlk doğrulama eşiği (hipotez) |
|---|---|---|
| G-01 | Talep hazırlamayı hızlandırmak | Kullanılabilirlik testinde ilk talebi ≤ 3 dakikada oluşturabilmek |
| G-02 | Belge teslimini kolaylaştırmak | Mobil testte ilk dosya yükleme ≤ 90 saniye |
| G-03 | Manuel takip yükünü azaltmak | Pilot ofislerde takip için harcanan sürede ≥ %30 azalma |
| G-04 | İşletmenin değer deneyimini hızlandırmak | Kayıttan ilk gönderilen talebe medyan ≤ 10 dakika |
| G-05 | İki pazarda satışa uygun temel sunmak | TR/EN akışları ve TL/USD checkout senaryoları uçtan uca çalışır |
| G-06 | Güvenilir veri işleme sağlamak | Kritik yetki açığı olmadan güvenlik kapısından geçiş |

*Bu değerler pazar gerçeği değil, pilotta yeniden değerlendirilecek ürün hedefleridir.*

### 3.2 MVP kapsamı

- Çalışma alanı, kullanıcı üyeliği, temel rol ve izinler.
- Alıcı kayıtları, grup oluşturma ve CSV içe aktarma.
- Belge/bilgi öğelerinden oluşan şablonlar; zorunlu/isteğe bağlı tanımları.
- Tek alıcıya Collection açma; aynı şablondan çoklu alıcıya ayrı Collection oluşturma.
- Kişiye özgü güvenli bağlantı, responsive alıcı ekranı, hesap açmadan yanıt.
- Dosya yükleme, güvenlik taraması, görüntüleme/indirme, onay/ret ve yeniden yükleme.
- E-posta daveti, eksik öğeler için planlı hatırlatmalar, son tarih ve temel kurallar.
- Dashboard, filtreli talep listesi, ZIP dışa aktarma, temel aktivite/audit kayıtları.
- TR/EN arayüz, workspace saat dilimi, TL/USD fiyat listesi ve abonelik denemesi.
- Saklama/silme politikası için asgari yönetim ve gerekli açıklamalar.

### 3.3 MVP dışında

Yapay zekâyla belge sınıflandırma; OCR; WhatsApp veya SMS gönderimi; iki yönlü e-posta alım/eşleştirme; hazır sektörel entegrasyonlar; e-imza; gelişmiş koşullu akış editörü; native iOS/Android uygulamaları; beyaz etiketleme; kurumsal SSO; gerçek zamanlı birlikte çalışma; global çoklu veri bölgesi seçimi (hukuki değerlendirmeye bağlı roadmap); otomatik belge doğruluğu garantisi.

## 4. Kullanıcılar, yetkilendirme ve organizasyon modeli

### 4.1 Aktörler

| Persona | İhtiyaç | Tipik eylem |
|---|---|---|
| Workspace Owner | Hesap, ödeme ve erişim kontrolü | Üyelik, abonelik, silme ve dışa aktarma yönetimi |
| Workspace Admin | Operasyon ve kullanıcı yönetimi | Ekip, şablon ve tüm collection yönetimi |
| Member | Günlük belge toplama | Kendi erişimindeki talepleri oluşturma ve kontrol etme |
| Viewer | Gözetim ve raporlama | Yetkili koleksiyonları yalnızca görüntüleme |
| Recipient | Belge/bilgi gönderme | Bağlantı ile yükleme, eksikleri tamamlama |
| Platform Support/Admin | Platform operasyonu | Abonelik/sağlık takibi; belge içeriğine varsayılan erişim yok |

### 4.2 Yetki matrisi (MVP)

| İşlem | Owner | Admin | Member | Viewer | Recipient |
|---|---|---|---|---|---|
| Workspace/billing yönetimi | Evet | Kısmi | Hayır | Hayır | Hayır |
| Üye davet/rol yönetimi | Evet | Evet (Owner hariç) | Hayır | Hayır | Hayır |
| Şablon oluştur/düzenle | Evet | Evet | Evet | Hayır | Hayır |
| Collection oluştur/gönder | Evet | Evet | Evet | Hayır | Hayır |
| Kendi eriştiği collection incele | Evet | Evet | Evet | Görüntüle | Kendi öğeleri |
| Belge indirme | Evet | Evet | Atanmış koleksiyonlar | İzin verilirse | Kendi yükledikleriyle sınırlı |
| Collection silme/retention ayarı | Evet | Yetkiliyse | Hayır | Hayır | Hayır |

**Kural:** Member erişimi varsayılan olarak kendisine atanmış collection'larla sınırlandırılır. Tüm backend sorguları `WorkspaceId` ve ek erişim kontrollerinden geçmelidir. Platform yöneticilerine müşteri dosyalarını okuyabilen genel bir “superuser” erişimi verilmez.

### 4.3 Çoklu organizasyon

Bir kullanıcı birden fazla Workspace'in üyesi olabilir; Workspace seçimi açıkça gösterilir. Workspace'ler arasında alıcı, dosya, şablon, etkinlik ve abonelik verisi paylaşılmaz. Workspace sahibi olmak, başka Workspace'e erişim sağlamaz.

## 5. Temel kavramlar ve veri sözlüğü

| Nesne | Tanım |
|---|---|
| Workspace | Aboneliğe ve izolasyon sınırına sahip işletme hesabı |
| User / Membership | Giriş yapan kullanıcı / Workspace içindeki rol ve üyeliği |
| Contact | Belge istenen birey veya kurum; iletişim bilgileri |
| ContactGroup | Tekrarlı talepler için alıcı listesi |
| Template | Yeniden kullanılabilir talep öğeleri ve ayarları |
| Collection | Tek bir alıcı için açılmış belge/bilgi toplama süreci |
| CollectionBatch | Aynı şablondan birden fazla alıcıya oluşturulan Collection grubu |
| Requirement | İstenen tek belge ya da bilgi alanı |
| Submission | Alıcının belli bir requirement için verdiği yanıt/yükleme |
| Document / DocumentVersion | Güvenli saklanan dosya, tekrar yüklemeleriyle birlikte sürümleri |
| Review | Yetkili kullanıcının kabul/ret işlemi ve gerekçesi |
| AccessLink | Kapsamı ve süresi sınırlandırılmış alıcı bağlantısı |
| ReminderPolicy / Notification | Hatırlatma kuralı ve gerçek mesaj teslimat kaydı |
| AuditEvent | Kim, ne zaman, hangi nesne üzerinde hangi işlemi yaptı kaydı |
| Subscription / UsageLedger | Plan, abonelik ve ölçülen kullanım |

Örnek: “Aralık 2026 Evrakları” bir **Template**; bunun 70 firmaya gönderilmesi bir **CollectionBatch**; her firma için ayrı takip edilmesi gereken süreç ise birer **Collection**'dır.

## 6. Fonksiyonel gereksinimler — MVP (P0)

### 6.1 Kayıt, çalışma alanı ve kullanıcı yönetimi

| ID | Gereksinim | Kabul kriteri |
|---|---|---|
| FR-001 | E-posta ile hesap açma/giriş | Doğrulanmamış e-posta ile hassas işlemler başlatılamaz; hata mesajları güvenli ve yerelleştirilmiş |
| FR-002 | Workspace oluşturma | Ad, fatura ülkesi, para birimi, dil ve saat dilimi tanımlanır |
| FR-003 | Üye daveti ve roller | Davet süreli ve iptal edilebilir; rol değişikliği sonraki isteklerde etkilidir |
| FR-004 | Workspace izolasyonu | Başka workspace ID'siyle veri ve dosya alınamaz; negatif erişim testleri geçer |
| FR-005 | Profil ve tercih ayarları | İsim, dil, saat dilimi ve temel bildirim tercihleri güncellenebilir |

### 6.2 Contact ve şablon yönetimi

| ID | Gereksinim | Kabul kriteri |
|---|---|---|
| FR-010 | Contact CRUD | Ad/ünvan ve erişim e-postasıyla kişi/kurum oluşturulur; arşivlenebilir |
| FR-011 | CSV içe aktarma | Önizleme, sütun eşleme, doğrulama, satır bazlı hata raporu bulunur |
| FR-012 | Contact Group | Kullanıcı alıcıları gruplara ekleyip çıkarabilir |
| FR-013 | Template CRUD | Başlık, açıklama, öğeler, zorunluluk ve sıralama kaydedilir |
| FR-014 | Requirement türleri | File, ShortText, LongText, Number, Date, SingleChoice desteklenir |
| FR-015 | Şablondan kopyalama | Collection oluşturulduğunda şablon snapshot'ı alınır; sonraki düzenlemeler aktif talebi değiştirmez |
| FR-016 | Şablonun yeniden kullanımı | Şablon tekli ve toplu taleplerde seçilebilir |

### 6.3 Collection yaşam döngüsü

| ID | Gereksinim | Kabul kriteri |
|---|---|---|
| FR-020 | Collection oluşturma | Alıcı, şablon/öğeler, mesaj, son tarih, sorumlu atanır |
| FR-021 | Toplu oluşturma | Çoklu alıcıya, her biri izole ayrı Collection'lar oluşturulur; kısmi hata raporlanır |
| FR-022 | Taslak ve gönderim | Taslak gönderilmeden alıcı tarafından açılamaz; gönderim kayıt altına alınır |
| FR-023 | Durum ve ilerleme | Alıcı bazında kabul edilen zorunlu öğe sayısı ve eksikler görünür |
| FR-024 | Süre ve bağlantı | Due date ile link expiration ayrıdır; süresi geçen talep “gecikti” görünür, otomatik silinmez |
| FR-025 | Tamamlama | Tüm zorunlu öğeler kabul edilmedikçe otomatik tamamlanmaz; yetkili override gerekçeli kayıtla yapılır |
| FR-026 | İptal / yeniden aç | İptal edilen talebe yeni gönderim yapılamaz; yeniden açma audit edilip bağlantı yenilenir |

### 6.4 Güvenli alıcı portalı

| ID | Gereksinim | Kabul kriteri |
|---|---|---|
| FR-030 | Hesapsız erişim | Davetteki özel link alıcıya yalnızca ilgili Collection'ı açar |
| FR-031 | Mobil uyumlu akış | iOS/Android güncel tarayıcılarda dosya seçme/kamera ve durum ekranı kullanılabilir |
| FR-032 | Yükleme yetkisi | Token kapsamı, geçerlilik, iptal, kota ve rate limit denetlenir |
| FR-033 | Çoklu dosya | Bir requirement için izin verilen sayıda dosya seçilebilir; yükleme ilerlemesi görünür |
| FR-034 | Açık açıklamalar | Her requirement için talep edenin açıklaması, zorunluluk ve izin verilen formatlar görünür |
| FR-035 | Kaldığı yerden devam | Geçerli link ile onaylanan öğeler ve bekleyenler tekrar görülür |
| FR-036 | Hassas bağlantı doğrulaması | İşletme hassas talep için e-posta OTP'yi etkinleştirebilir; OTP brute-force korumalıdır |

**Güvenlik notu:** Hesapsız erişim anonim/sınırsız erişim değildir. Özel bağlantı bir erişim yetkisidir; bağlantı sızarsa risk doğar. Hassas senaryolarda OTP politikası ve kısa geçerlilik süresi önerilir.

### 6.5 Dosya, inceleme ve yeniden talep

| ID | Gereksinim | Kabul kriteri |
|---|---|---|
| FR-040 | Dosya yükleme | Varsayılan PDF, PNG/JPG, DOCX, XLSX, CSV; dosya başına önerilen başlangıç limiti 25 MB (konfigüre edilebilir) |
| FR-041 | Güvenlik hattı | Dosya karantinaya alınır; tür/uzantı kontrolü ve zararlı yazılım taraması geçmeden erişilebilir olmaz |
| FR-042 | İnceleme kuyruğu | Yetkili kullanıcı ReadyForReview öğelerini listeler; PendingScan dosyaları önizlenmez/indirilmez |
| FR-043 | Kabul veya ret | Ret sırasında gerekçe zorunludur; alıcı eksik/ret durumunu açıkça görür |
| FR-044 | Yeniden yükleme | Yeni Submission/Version oluşturulur; önceki sürüm audit ve saklama politikasına göre korunur |
| FR-045 | Yetkili indirme | Her dosya talebinde izin tekrar kontrol edilir; kısa ömürlü indirme linki üretilir |
| FR-046 | ZIP dışa aktarma | Yetkili kişi collection/batch dosyalarını güvenli asenkron job ile dışa aktarır; dosyalar anlamlı klasörlenir |

### 6.6 E-posta ve hatırlatma motoru

| ID | Gereksinim | Kabul kriteri |
|---|---|---|
| FR-050 | İlk davet | Alıcıya TR/EN dilinde, işletme adı, son tarih ve özel bağlantı içeren e-posta gider |
| FR-051 | ReminderPolicy | Varsayılan “3 gün önce / son gün / 3 gün sonra” kuralı düzenlenebilir; zaman dilimi dikkate alınır |
| FR-052 | Eksik öğe odaklı mesaj | Yalnızca bekleyen/reddedilen gerekli öğeler özetlenir; tamamlananlar yeniden istenmez |
| FR-053 | Duruma göre durdurma | Completed/Cancelled için hatırlatma gönderilmez; review bekleyen öğe alıcıdan tekrar istenmez |
| FR-054 | Sağlam teslimat | Outbox + retry + idempotency; aynı kural/collection için aynı bildirim tekrarlanmaz |
| FR-055 | İletişim tercihleri | Zorunlu işlem mesajları ve ticari pazarlama mesajları ayrı tutulur |

### 6.7 Dashboard, kayıt ve abonelik

| ID | Gereksinim | Kabul kriteri |
|---|---|---|
| FR-060 | Dashboard | Aktif, geciken, inceleme bekleyen, tamamlanan collection sayısı ve filtreler |
| FR-061 | Arama/filtre | Contact, sorumlu, tarih, durum ve batch filtreleri uygulanabilir |
| FR-062 | Audit trail | Oluşturma, davet, erişim, upload, review, indirme, silme, rol değişikliği kaydedilir |
| FR-063 | Plan/deneme | 14 günlük deneme; plan limitleri backend'de uygulanır, ödeme akışı TR/global yapılandırılır |
| FR-064 | Kullanım gösterimi | Aktif collection, ekip üyesi ve depolama sayacı görünür |
| FR-065 | Kota davranışı | Kota dolduğunda mevcut alıcıların kritik işlemleri aniden engellenmez; yeni collection açımı sınırlanır |

## 7. MVP sonrası gereksinimler (P1 / P2)

| Öncelik | Özellik | Açıklama |
|---|---|---|
| P1 | Recurring Collection | Aylık/çeyreklik/yıllık yeni talepler oluşturma ve takip |
| P1 | Koşullu gereksinim | Form yanıtına göre ek belge alanları açma |
| P1 | Paylaşılan alıcı gelen kutusu | Aynı işletmeden gelen birden çok talebi tek ekranda görme |
| P1 | Google Drive / OneDrive | Kabul edilen dosyayı dış sistemde depolama ve başarı/tekrar deneme takibi |
| P1 | Branding | İşletme logo, renk, e-posta gönderici kimliği |
| P1 | API & Webhooks | İzinli entegrasyon ve olay bildirimleri |
| P1 | Gelişmiş Analytics | Gecikme, tamamlanma, ilk seferde kabul, manuel takip oranı |
| P2 | OCR / AI Precheck | Belge türü/dönem/okunabilirlik için insan onaylı uyarılar |
| P2 | WhatsApp/SMS | Ülke, izin ve teslimat kurallarına bağlı ek kanal |
| P2 | Expiry & Renewals | Ruhsat, sigorta, sertifika geçerlilik ve yenileme takipleri |
| P2 | SSO / SCIM / White-label | Kurumsal müşteriler için kimlik ve marka özellikleri |
| P2 | Çoklu depolama bölgesi | Sözleşme ve mevzuat değerlendirmesine dayalı region seçimi |

## 8. Uçtan uca kullanıcı senaryoları

### UC-01 — İlk kayıt ve ilk belge talebi

**Aktör:** Workspace Owner.  
**Ön koşul:** E-posta ile kayıt ekranı açık.  
**Ana akış:** Hesap oluştur → e-posta doğrula → workspace kur → dili/saat dilimini seç → örnek veya boş şablon seç → Contact gir → belge öğelerini düzenle → önizle → gönder → dashboard'dan ilerlemeyi gör.  
**Alternatifler:** Davet e-postası teslim edilemediğinde durum “delivery failed” olur; kullanıcı yeniden deneyebilir. Ücretli kota dolduysa yeni talep açılamaz; sistem mevcut işleri bozmaz.  
**Başarı:** Collection Active; davet oluşturulmuş; audit kaydı mevcut.

### UC-02 — Mobil alıcı belge teslimi

**Aktör:** Recipient.  
**Ön koşul:** Geçerli kişisel bağlantı.  
**Ana akış:** Linke tıkla → talep eden işletmeyi doğrula → gereken öğeleri gör → gizlilik bilgilendirmesini oku → dosya/bilgi yükle → yükleme/tarama durumunu gör → açık öğeleri tamamla → teslim özetini gör.  
**Alternatifler:** Link iptal/süresi dolmuş; yanlış format; kota; kesintili mobil internet; antivirüs karantinası; OTP gerekir; geçersiz/tekrar upload.  
**Başarı:** Gönderim sisteme güvenle kaydedilmiş, tarama başarılıysa inceleme kuyruğuna alınmış.

### UC-03 — Yanlış belge ve yeniden talep

**Aktör:** Member.  
**Ana akış:** Review kuyruğunu aç → belgeyi incele → “Reject” seç ve gerekçe yaz → alıcıya işlem e-postası gönder → alıcı yeni sürüm yükle → yeni sürümü incele → kabul et.  
**Başarı:** En son geçerli sürüm kabul edilir; tüm eski kararlar kaybolmadan audit'te durur. Reddedilen öğe, alıcıdan işlem bekleniyor olarak görünür.

### UC-04 — Toplu gönderim

**Aktör:** Admin.  
**Ana akış:** CSV yükle → doğrulama hatalarını gider → 100 alıcı seç → şablon ve son tarih ata → toplam alıcı/plan limitini önizle → gönder → batch dashboard'u aç.  
**Başarı:** 100 ayrı Collection oluşur; başarısız satırlar raporlanır; alıcıların birbirlerinin belgelerine erişimi yoktur.

### UC-05 — Geciken sürecin otomatik takibi

**Aktör:** Automation Worker.  
**Ana akış:** Schedule tetiklenir → due date ve saat dilimi hesaplanır → eksik öğeler belirlenir → policy ve throttling değerlendirilir → idempotent notification oluşturulur → e-posta gönderilir → teslimat ve hata kaydı tutulur.  
**Başarı:** Tamamlanan/review bekleyen gereksinimler için gereksiz hatırlatma yoktur. Aynı tetikleyici iki kez çalışsa da tek bildirim oluşur.

### UC-06 — Güvenli indirme ve saklama

**Aktör:** Yetkili Member/Admin.  
**Ana akış:** Tamamlanan collection'ı aç → indirme/ZIP dışa aktarma talep et → yetki kontrolü → indirme job'u ve süreli bağlantı oluştur → kullanıcı indirir → audit event yazılır.  
**Başarı:** İndirme yetkisi olmayan kullanıcı bağlantı tahmin ederek dosya alamaz; saklama süresi sonunda imha iş akışı çalışır.

## 9. Durum makineleri ve iş kuralları

### 9.1 Collection durumları

- **Draft:** Henüz gönderilmemiş; düzenlenebilir.
- **Active:** Gönderilmiş; alıcı yanıt verebilir.
- **Completed:** Gerekli tüm öğeler kabul edilmiş veya gerekçeli istisna uygulanmış.
- **Cancelled:** Talep iptal edilmiş; yeni gönderim kabul edilmez.
- **Archived:** Kapalı dosyanın operasyonel listeden çıkarılmış görünümü; saklama kuralları yine geçerli.

**Overdue** kalıcı durum değildir; `DueAt < Now` ve açık/eksik collection olmasına göre hesaplanan etikettir. **LinkExpired** ayrı erişim durumudur. Kullanıcı yetkisi ve audit kaydıyla Completed → Active yeniden açılabilir.

### 9.2 Requirement durumları

- **Pending:** Alıcıdan yanıt bekleniyor.
- **Uploaded:** Yükleme alındı; tarama/işleme devam ediyor.
- **ReadyForReview:** Güvenlik kontrolleri başarıyla geçti; çalışan inceleyebilir.
- **Accepted:** Çalışan kabul etti.
- **Rejected:** Gerekçeli ret; alıcının yeni yanıtı gerekli.
- **NotApplicable:** Yetkili kullanıcı bu öğeyi gerekçeyle devre dışı bıraktı.
- **Quarantined:** Güvenlik kontrolü başarısız; alıcıya güvenli hata gösterilir.

Metin/sayı/tarih/choice alanları dosya taraması gerektirmez fakat doğrulama ve gerektiğinde inceleme aşamasından geçer. Bir requirement için birden fazla submission olabilir; aktif sonuç, en yeni geçerli inceleme kararına bağlıdır.

### 9.3 Çekirdek iş kuralları

1. **BR-01:** Collection tamamlanma oranı, isteğe bağlı öğelerden bağımsız olarak zorunlu öğeler üzerinden hesaplanır; isteğe bağlılar ayrıca görünür.
2. **BR-02:** Active collection üzerinde şablon güncellemesi otomatik uygulanmaz; açık talebi değiştirmek yetkili ve audit'li ayrı bir eylemdir.
3. **BR-03:** Sadece gerçekten alıcıdan eylem bekleyen öğeler için hatırlatma yapılır.
4. **BR-04:** `DueAt`, kullanıcı workspace saat diliminde gösterilir; veritabanında UTC saklanır.
5. **BR-05:** Hiçbir dosya güvenlik taraması tamamlanmadan kullanıcıya indirilebilir hale gelmez.
6. **BR-06:** Yükleme linki Collection/Recipient'a bağlıdır, yeniden verilebilir, iptal edilebilir ve süreli olur; “tek kullanımlık” olduğu varsayılmaz.
7. **BR-07:** Plan limiti backend'de uygulanır; iptal edilen koleksiyonların kota etkisi fiyat politikasında açıkça belirtilir.
8. **BR-08:** Silme hakkı, yasal saklama zorunlulukları ve müşteri talimatlarıyla birlikte ele alınır; geri alınamaz silme ayrı onay akışı ister.
9. **BR-09:** Dosya içeriği uygulama loglarında, e-posta gövdelerinde veya analitik event'lerinde saklanmaz.
10. **BR-10:** Ödeme başarısızlığı aktif alıcıları beklenmedik biçimde kilitlemez; sınırlı grace period ve erişim politikası tanımlanır.

## 10. Bilgi mimarisi ve ekran envanteri

### 10.1 Pazarlama ve kayıt

`/tr`, `/en`, Features, Solutions, Templates, Pricing, Security, Login, Sign up, Forgot password, Legal. Ülke/dil seçimi kullanıcının kontrolünde olmalıdır; yalnız IP'ye dayalı zorunlu yönlendirme yapılmamalıdır.

### 10.2 İşletme paneli

| Ekran | Temel bileşenler | Ana eylem |
|---|---|---|
| Dashboard | Toplam aktif, overdue, incelemede, tamamlanan; son etkinlik | İncelemeye veya yeni talebe git |
| Collections | Tablo, arama, durum/kişi/tarih filtresi, batch etiketi | Yeni collection oluştur |
| Collection Detail | Alıcı, öğeler, submission geçmişi, timeline, eylemler | İncele/reddet/onayla/hatırlat |
| New Collection | Template → alıcı → öğeler → süre → mesaj → önizleme | Gönder |
| Contacts | Contact listesi, içe aktarma, gruplar | Contact ekle |
| Templates | Şablon kartları, editör, kopyalama | Şablon oluştur |
| Reviews | Kontrol bekleyen öğeler, dosya önizleme | Karar ver |
| Activity | Audit/talep aktivite tablosu | Filtrele |
| Team & Settings | Kullanıcılar, roller, locale, retention | Ayarları yönet |
| Billing & Usage | Plan, fatura, kota, kullanım | Planı değiştir |

### 10.3 Alıcı ekranı

**Tek sayfa, düşük sürtünme:** Kurum adı ve güven veren başlık → kısa açıklama → son tarih → ilerleme çubuğu → öğe kartları → yükleme/yanıt alanı → durum/ret gerekçesi → tamamlanma mesajı. Gerekirse dil değiştiricisi ve OTP adımı. Alıcıya workspace içindeki diğer kişiler/collection'lar gösterilmez.

**Erişilebilirlik hedefi:** WCAG 2.2 AA; klavye erişimi, görünür odak, yeterli kontrast, açık hata mesajları ve mobil hedef boyutları.

## 11. Veri modeli ve teknik sınırlar

### 11.1 Önerilen çekirdek tablolar

`Workspaces`, `Users`, `WorkspaceMemberships`, `Invitations`, `Contacts`, `ContactGroups`, `ContactGroupMembers`, `Templates`, `TemplateRequirements`, `Collections`, `CollectionBatches`, `CollectionRequirements`, `Submissions`, `Documents`, `DocumentVersions`, `DocumentReviews`, `AccessLinks`, `ReminderPolicies`, `NotificationOutbox`, `NotificationDeliveries`, `AuditEvents`, `Subscriptions`, `UsageLedger`, `DeletionJobs`.

**Temel alanlar:** Her tenant nesnesinde `Id`, `WorkspaceId`, `CreatedAt`, `UpdatedAt`, gerektiği yerde `CreatedBy`, `RowVersion` ve yaşam döngüsü durumları; dosyalar için `StorageKey`, `ContentHash`, `MimeType`, `Size`, `ScanStatus`, `EncryptionKeyRef`, `RetentionUntil`.

**Kritik ilişki:** `Workspace 1..N Collections`; `Collection 1..N Requirements`; `Requirement 1..N Submissions`; `Submission 0..N DocumentVersions`; `CollectionBatch 1..N Collections`. Her bağıntı Workspace sınırı içinde doğrulanır.

### 11.2 Önerilen uygulama mimarisi

- **Frontend:** Next.js + TypeScript; işletme paneli ve responsive alıcı deneyimi; TR/EN internationalization.
- **Backend:** ASP.NET Core **.NET 10 LTS**; modular monolith, Clean Architecture prensipleri; açık modül sınırları.
- **Veritabanı:** PostgreSQL + EF Core, migration, optimistic concurrency.
- **Dosyalar:** Private S3-compatible object storage; signed upload/download URLs; encryption at rest.
- **Asenkron işleme:** DB Outbox + background worker (ilk sürüm); AV scan, e-posta, ZIP export, deletion job. Gerektiğinde ayrı broker'a geçiş.
- **Gözlemlenebilirlik:** OpenTelemetry tarzı correlation, structured log, metrics, error tracing; PII maskesi.
- **DevOps:** Docker, CI/CD, ayrı dev/staging/prod, IaC, dependency scanning, düzenli yedekleme.

**İlk sürümde mikroservis, MongoDB ve ayrı Redis cluster zorunlu değildir.** Seçim somut performans veya organizasyon ihtiyacı çıkarsa tekrar değerlendirilir.

### 11.3 API yüzeyi (öneri)

| Metot | Endpoint | Amaç |
|---|---|---|
| POST | `/api/v1/workspaces` | Workspace oluşturma |
| GET/POST | `/api/v1/contacts` | Liste/oluşturma |
| POST | `/api/v1/contacts/import` | CSV içe aktarma |
| GET/POST | `/api/v1/templates` | Şablon listesi/oluşturma |
| POST | `/api/v1/collections` | Tekli talep oluşturma |
| POST | `/api/v1/collection-batches` | Toplu talep oluşturma |
| POST | `/api/v1/collections/{id}/send` | Gönder |
| GET | `/api/v1/collections/{id}` | Detay ve öğeler |
| POST | `/api/v1/requirements/{id}/reviews` | Kabul/ret |
| GET | `/api/v1/portal/{token}` | Alıcıya yetkili görünüm |
| POST | `/api/v1/portal/{token}/uploads` | Güvenli upload oturumu başlatma |
| POST | `/api/v1/portal/{token}/submissions` | Yanıtı tamamlama |
| POST | `/api/v1/collections/{id}/exports` | ZIP dışa aktarma job'u |
| GET | `/api/v1/billing/usage` | Kullanım ve limitler |

Tüm state-changing API'lerde uygun yetki, doğrulama ve gerektiğinde idempotency anahtarı; hata çıktısında makinece işlenebilir kod + TR/EN mesaj kullanılır. Alıcı portalı endpoint'leri admin API'sinden ayrı rate limit ve korumayla çalışır.

## 12. Güvenlik, gizlilik ve mevzuat gereksinimleri

### 12.1 Veri koruma modeli

Çoğu müşteri dosyası senaryosunda iş alanı sahibi işletme, veri işlemenin amaç ve araçlarını belirleyen taraf; DocRelay ise hizmet kapsamında veri işleyen konumunda olabilir. Gerçek roller kullanım senaryosu ve sözleşmeyle incelenmelidir. Kullanıcılara gerektiği yerde özelleştirilebilir aydınlatma içeriği sunulur; onay kutusu ile açık rıza aynı şey olarak modellenmez.

**Kapsam sınırı:** Ürün sektör bağımsız olsa da sağlık verisi, biyometrik veri, çocuklara ait veri ve düzenlemeye tabi yüksek hassasiyetli dosyaların kullanımı; ayrı risk değerlendirmesi, sözleşme ve yeterli kontroller tamamlanmadan varsayılan olarak açılmamalıdır. Müşteri belgeleri model eğitimi için kullanılmaz.

**MVP ön koşulları:** Privacy Policy, Terms, DPA taslağı, alt işleyen listesi, veri saklama/silme akışları, veri erişim ve ihlal müdahale prosedürü, TR/AB aktarım değerlendirmesi, alıcıya anlaşılır bilgilendirme sunumu. Türkiye'de yurt dışına aktarım mevzuatı ve gerekirse standart sözleşmeler için uzman incelemesi gerekir. Global satış, her ülkenin mevzuatına otomatik uyumluluk anlamına gelmez.

### 12.2 Teknik güvenlik kontrol listesi

- Tenant isolation testleri: çapraz Workspace ID, dosya anahtarı, export job ve background worker dahil.
- MFA en az Owner/Admin için açılabilir; production erişimleri için zorunlu.
- AccessLink: tahmin edilemeyen token, hash saklama, scoped permission, expiry, revoke, rate limit, brute-force koruma.
- File upload: allowlist, MIME/içerik kontrolü, dosya boyutu limitleri, rastgele storage key, private bucket, malware scan, quarantine; upload edilen dosyayı doğrudan çalıştırmama.
- İndirme: en az yetki, süreli URL, no public listing, audit, tarama öncesi erişim yok.
- Şifreleme: transit TLS; storage ve backup encryption; anahtar rotasyonu planı.
- Alıcı e-postası: gereksiz kişisel veri ve belge içeriği e-postaya eklenmez.
- Audit: değişmez/eklemeli kayıt yaklaşımı; kimlik, nesne, zaman, aksiyon, sonuç; gereksiz PII yok.
- Silme ve yedek: süreye bağlı silme job'u, silme kanıtı; yedeklerden temizlenme takvimi dokümante edilir.
- SDLC: SAST/dependency scan, secrets scanning, security test, backup/restore tatbikatı, erişim incelemesi.

### 12.3 Veri saklama kararı

Öneri: Collection kapanınca varsayılan saklama penceresi (örneğin 90 gün) tanımlanabilir; ancak bu **hukuki karar değil, ürün hipotezidir**. Varsayılan süre, her pazarın ve müşteri sektörünün yükümlülükleri incelenerek seçilmelidir. Müşteri hesabı sonlandırma, aktif yasal saklama ve silme talepleri ayrıştırılmalıdır.

## 13. Yerelleştirme, fiyatlandırma ve ödeme

### 13.1 Lokalizasyon

Tüm UI, e-posta, hata kodu/mesajı, tarih ve sayı formatları TR/EN destekler. İçerik şablonu dili gönderen işletme tarafından seçilir; alıcı kendi ekran dilini değiştirebilir. Tüm timestamp'ler UTC saklanır; workspace saat diliminde gösterilir. İsim, adres ve veri alanları Unicode destekler.

### 13.2 İlk fiyat hipotezi

| Plan | Türkiye / ay | Global / ay | Önerilen aktif Collection limiti | Kullanıcı | Depolama |
|---|---:|---:|---:|---:|---:|
| Starter | 399 TL | $19 | 15 | 1 | 5 GB |
| Professional | 999 TL | $49 | 75 | 3 | 25 GB |
| Business | 2.490 TL | $99 | 250 | 10 | 100 GB |

Bu tutarlar **doğrulanmamış fiyat hipotezidir**; vergiler, yıllık indirim, ek kullanım ve eşzamanlı taleplerin sayım yöntemi pilot sonrasında netleşir. Ücretsiz deneme için başlangıç önerisi 14 gündür. Belge gönderen kişiler ücret ödemez.

### 13.3 Ticari ve ödeme kuralları

- Fatura ülkesi, doğrulanmış ödeme profili ve ticari koşullarla bölgesel fiyat belirlenir; yalnızca IP adresi kullanılmaz.
- Checkout para birimi ile vergilendirme ve faturanın hukuki sağlayıcısı birbirinden ayrı ele alınır.
- Ödeme sağlayıcısı bir veya birden fazla olabilir; backend'de `BillingProvider` soyutlaması vardır.
- Trial bitişi, grace period, başarısız ödeme ve iptal senaryoları tasarlanır; veri kaybı ya da mevcut belgeye anlık erişim kesilmesi önlenir.
- Türkiye ve global fiyatlar, ilk görüşmelerde Van Westendorp benzeri fiyat testi veya gerçek ödeme teklifiyle doğrulanır.

## 14. Analitik, olaylar ve başarı ölçümü

### 14.1 North Star Metric

**Aylık tamamlanan Collection sayısı** (minimum bir gerekli öğe içeren ve alıcıdan gerçekten yanıt alınan, sonradan silinmiş olsa dahi kişisel içerik taşımayan metrik). Yalnız gönderilen e-postalar değil, çözülen gerçek iş ölçülür.

### 14.2 Ürün metriği

| Metrik | Tanım | İlk hedef/yorum |
|---|---|---|
| Activation Rate | Signup sonrası 7 günde ilk collection gönderen workspace oranı | Pilot baz çizgisi oluşturulur |
| Time to First Request | Signup → ilk gönderilmiş collection | Medyan ≤ 10 dk hedef |
| Recipient Completion Rate | Alıcının gerekli öğeleri tamamladığı Collection / aktif gönderilenler | Segment bazlı izlenir |
| Time to Completion | İlk davet → Accepted required items tamamı | Medyan, p75, p90 |
| First-pass Acceptance | İlk submission'da kabul edilen öğe oranı | Öğrenme metriği |
| Manual Follow-up Rate | İnsan tarafından takip gerektiren Collection oranı | Pilot öncesi/sonrası kıyas |
| Upload Failure Rate | Başarısız yükleme / toplam yükleme denemesi | Alarm eşikleri konur |
| MRR / Trial-to-Paid | Gelir / ödeme dönüşümü | TR ve global ayrı raporlanır |
| Gross Margin per Workspace | Gelir - doğrudan altyapı/işlem maliyeti | Depolama, transfer, tarama, e-posta dahil |

### 14.3 Olay şeması

Önerilen event'ler: `workspace_created`, `template_created`, `collection_created`, `collection_sent`, `recipient_link_opened`, `submission_started`, `submission_uploaded`, `scan_failed`, `requirement_accepted`, `requirement_rejected`, `reminder_sent`, `collection_completed`, `export_requested`, `trial_started`, `subscription_activated`. Analitik sistemine dosya adı, e-posta adresi, belge içeriği veya kimlik numarası gönderilmez; pseudonymous ID kullanılır.

## 15. Fonksiyonel olmayan gereksinimler (NFR)

| ID | Alan | İlk hedef / yayın kapısı |
|---|---|---|
| NFR-01 | Availability | Beta dahili hedef ≥ %99,5 aylık; müşteri SLA'sı ayrıca tanımlanır |
| NFR-02 | Performans | ılımlı test yükünde admin API p95 < 500 ms (dosya transferi hariç) |
| NFR-03 | Upload UX | 25 MB'lık dosyada bağlantı kopması için açık hata/tekrar deneme; gizli veri kaybı yok |
| NFR-04 | Recovery | Hedef RPO ≤ 24 saat, RTO ≤ 8 saat; restore tatbikatıyla doğrulanır |
| NFR-05 | Ölçeklenebilirlik | İlk 100 workspace için yük/saklama modellemesi; plan dışı yükte koruma |
| NFR-06 | Erişilebilirlik | WCAG 2.2 AA hedefi; klavye, ekran okuyucu ve mobil test |
| NFR-07 | Güvenlik | Yayın öncesi kritik/yüksek yetki ve dosya güvenliği bulgusu sıfır |
| NFR-08 | Gözlemlenebilirlik | Hata, job, teslimat ve tarama metrikleri için dashboard/alarm |
| NFR-09 | Veri bütünlüğü | Transactional outbox; çift event ve tekrar gönderimde idempotent davranış |
| NFR-10 | Uyumluluk | TR ve global sözleşme/veri aktarım kararları hukuki incelemeye sunulmuş |

Performans ve availability hedefleri taahhüt edilmiş SLA değildir. Gerçek yük profili, altyapı ve maliyet testleri sonrasında resmileştirilir.

## 16. MVP için uçtan uca kabul testleri

| Test ID | Senaryo | Geçme koşulu |
|---|---|---|
| AT-01 | Owner 3 dakikada ilk Collection oluşturur | Temel akış tamamlanır, kayıt kaybolmaz |
| AT-02 | Aynı şablon 50 farklı alıcıya gönderilir | 50 bağımsız Collection; başka alıcının dosyası görünmez |
| AT-03 | Alıcı mobilde PDF yükler | Tarama sonrası inceleme kuyruğunda belirir; güvenli önizleme mümkündür |
| AT-04 | Zararlı/uygunsuz dosya yüklenir | Karantina; indirme/önizleme engeli; audit ve güvenli hata |
| AT-05 | Kullanıcı yanlış workspace document ID'sini dener | 403/404; içerik ve metadata sızmaz |
| AT-06 | İnceleyen belgeyi reddeder | Gerekçe zorunlu, alıcı yeniden yükleyebilir, önceki sürüm izlenebilir |
| AT-07 | Hatırlatma worker aynı olayı 2 kez işler | Tek e-posta; idempotency kaydı ve retry doğru |
| AT-08 | Tüm zorunlu öğeler onaylanır | Collection Completed; aktif reminder durur |
| AT-09 | Link iptal edilir / süresi dolar | Yeni alıcı işlemleri reddedilir, geçmiş kayıtlar korunur |
| AT-10 | Billing kotası aşılır | Yeni collection engellenir; mevcut alıcının güvenli teslimi devam eder |
| AT-11 | TR kullanıcı hesabı / EN alıcı portalı | Tüm sistem/işlem mesajları seçilen dilde doğru görüntülenir |
| AT-12 | Retention job çalışır | Kapsamdaki dosyalar silinir, audit korunması hukuki politikaya uyar |
| AT-13 | Yedekten geri dönülür | Tanımlanan RPO/RTO koşulları altında kayıtlar doğrulanır |
| AT-14 | Bir kullanıcıdan rol alınır | Eski signed URL/oturum davranışları güvenlik politikasına göre yönetilir |

## 17. Çıkış planı ve sürüm kapsamı

### Faz 0 — Discovery ve tasarım (1–2 hafta hedef)

15–20 görüşme (Türkiye ve globalden); 5–8 moderasyonlu kullanıcı testi; personelar ve JTBD; Figma prototip; teknik risk analizi; PRD onayı. Çıktı: netleşmiş MVP, onaylanmış veri işleme yaklaşımı, ilk fiyat testleri.

### Faz 1 — Core MVP geliştirme (4–6 hafta hedef)

Workspace/Auth; Contact; Template; Collection; Recipient Portal; Upload/Scan; Review; Reminder; Audit; temel dashboard. Çıktı: güvenli staging uçtan uca akış.

### Faz 2 — Pilot ve production hazırlığı (3–4 hafta hedef)

Gerçek beta müşteri testleri; ödeme/fatura; operasyonel raporlar; yedekten dönüş; güvenlik testi; kullanım limitleri; KVKK/GDPR belge ve sözleşmelerin uygunluk değerlendirmesi. Çıktı: kontrollü ödeme alan pilot.

### Faz 3 — TR+Global lansman

TR/EN landing pages, sektör özelinde örnek şablon kütüphanesi, destek dokümantasyonu, self-service onboarding, ölçüm ve satış denemeleri. Her iki pazarda eş zamanlı **ürün erişimi** sağlanır; reklam bütçeleri edinme verisine göre ayrı yönetilir.

**Takvim notu:** 8–12 haftalık uygulama takvimi garanti değildir. Özellikle güvenlik ve hukuki uyumluluk yayın kapısıdır; tarihten önce gelir.

## 18. Riskler, bağımlılıklar ve azaltma planı

| Risk | Etki | Azaltma / karar |
|---|---|---|
| Her sektöre hitap edip değer önerisinin belirsizleşmesi | Yüksek | Tek iş akışı; sektörlere özel landing page ve template; tek ürün çekirdeği |
| Ürünün mevcut portallardan ayırt edilememesi | Yüksek | Hız, mobil alıcı UX, akıllı durum/hatırlatma; pilot ile ölçme |
| Veri ihlali / yanlış workspace erişimi | Kritik | İzolasyon, güvenlik testleri, private storage, izin denetimi |
| Global/TR veri aktarım belirsizliği | Kritik | Bölgesel veri akışı haritası, sözleşme ve hukuk incelemesi |
| Depolama ve e-posta maliyeti artışı | Orta/Yüksek | Kotalar, retention, lifecycle, usage ledger, birim maliyet analizi |
| Spam ve phishing amacıyla kötüye kullanım | Yüksek | Domain/email verification, rate limiting, abuse detection, kapatma prosedürü |
| Trial → Paid dönüşüm düşüklüğü | Orta | İlk değer süresini düşürme, nitelikli trial, onboarding iyileştirme |
| Alıcı linkinin paylaşılması | Yüksek | Expiry/revoke; hassas collection OTP; açık güvenlik anlatımı |
| Tek geliştiricinin kapsamı yetiştirememesi | Yüksek | P0/P1 ayrımı, modüler monolith, kritik olmayan özellikleri erteleme |
| Ticari isim çakışması | Orta/Yüksek | Marka ve alan adı araştırması; lansman öncesi yeniden adlandırma kararı |

## 19. Yayın kararı (Go/No-Go)

**Teknik:** Tüm P0 iş akışları; kritik AT testleri; çapraz tenant güvenlik testleri; AV/quarantine; log/alarmlar; yedekten dönme; ödeme webhooks; kullanım kotası.

**Hukuki/operasyonel:** Hizmet şartları, gizlilik, veri işleme sözleşmeleri ve alt işleyen listesi; aydınlatma ekranları; silme/veri talebi prosedürü; aktarım/region değerlendirmesi; olay müdahale planı.

**Ürün:** TR/EN uçtan uca; mobil alıcı UX; ilk kullanıcı testleri ve beta geri bildirimi; destek ve yardım içeriği; gerçek para ile test aboneliği/faturalandırma.

**Ticari:** Ülke bazlı fiyat hipotezi, tahsilat sağlayıcı kararı, iade ve trial politikası, GA event ve funnel takibi.

**No-Go:** Kritik güvenlik açığı, veri silme veya erişim ayrımı hatası, bilinmeyen veri aktarım yolu, test edilmemiş dosya tarama hattı ya da tahsilat/fatura işlemlerinin hukukî belirsizliği.

## 20. Karar bekleyen konular

| ID | Açık karar | PRD'deki başlangıç önerisi | Karar aşaması |
|---|---|---|---|
| D-01 | Ticari ürün adı ve domain | DocRelay geçici kod adı | Lansman öncesi |
| D-02 | İlk storage bölgesi | TR/AB hukuki değerlendirme sonrası seç | Architecture review |
| D-03 | Varsayılan retention | Örnek 90 gün; hukuki onay gerekli | Legal review |
| D-04 | Guest OTP varsayılanı | Hassas taleplerde zorunlu; diğerlerinde yapılandırılabilir | Security review |
| D-05 | E-posta sağlayıcısı | Deliverability, bölge ve maliyete göre seç | Implementation |
| D-06 | Ödeme sağlayıcısı | Önce tek sağlayıcıyla TR + global feasibility test | Commercial/legal |
| D-07 | Aktif Collection sayımı | Tamamlanmamış ve iptal edilmemiş açık süreçler | Pricing pilot |
| D-08 | Dosya format ve boyutu | PDF/JPG/PNG/DOCX/XLSX/CSV; 25 MB | Beta pilot |
| D-09 | Kişisel/kurumsal contact ayrımı | Tek Contact çekirdeği + tür alanı | Design review |
| D-10 | İlk pazarlama kanalı | İçerik/SEO + hedefli doğrudan satış | Pilot |
| D-11 | Yeniden açma/override hakları | Owner/Admin + gerekçe + audit | Security review |
| D-12 | AI kullanım yaklaşımı | Varsayılan kapalı; V2, ayrı açıklama ve izin | Post-MVP |

## 21. Önceliklendirilmiş ilk geliştirme backlog'u

1. **Epic 01 — Workspace & Identity:** FR-001–005, üyelik/rol güvenliği, billing country ve locale.
2. **Epic 02 — Contacts:** FR-010–012, CSV importer ve gruplar.
3. **Epic 03 — Templates:** FR-013–016, requirement editor ve snapshot.
4. **Epic 04 — Collection Engine:** FR-020–026, batch, state machine, progress.
5. **Epic 05 — Recipient Experience:** FR-030–036, secure links, OTP opsiyonu, mobile UX.
6. **Epic 06 — Document Pipeline:** FR-040–046, quarantine, scanner, versions, reviews, ZIP.
7. **Epic 07 — Automation:** FR-050–055, notification outbox, retries, delivery status.
8. **Epic 08 — Dashboard & Audit:** FR-060–062, metrik panosu, filtre ve audit trail.
9. **Epic 09 — Billing & Usage:** FR-063–065, trial, quota, invoice/provider integration.
10. **Epic 10 — Hardening & Launch:** Security, privacy, localization, tests, docs, monitoring.

Her Epic, ayrı bir teknik tasarım (ADR), birim/integrasyon/E2E testleri ve release kabul kriterleriyle parçalara ayrılmalıdır.

## 22. Kaynaklar ve doğrulama notları

1. Microsoft .NET Support Policy (10 Kasım 2026 güncellemesi): https://dotnet.microsoft.com/en-us/platform/support/policy
2. OWASP File Upload Cheat Sheet: https://cheatsheetseries.owasp.org/cheatsheets/File_Upload_Cheat_Sheet.html
3. KVKK — Yurt dışına kişisel veri aktarımı: https://www.kvkk.gov.tr/Icerik/2053/Yurtdisina-Aktarim
4. KVKK — Aydınlatma yükümlülüğü: https://www.kvkk.gov.tr/Icerik/2033/Aydinlatma-Yukumlulugu-
5. KVKK — Açık rıza ve aydınlatma metinlerinin ayrılması (2026): https://www.kvkk.gov.tr/Icerik/8710/veri-sorumlulari-tarafindan-acik-riza-ve-aydinlatma-metinlerinin-ayri-ayri-duzenlenmesi-gerektigi-hakkinda-kisisel-verileri-koruma-kurulunun-18-02-2026-tarihli-ve-2026-347-sayili-ilke-kararina-iliskin-kamuoyu-duyurusu
6. W3C — WCAG 2.2: https://www.w3.org/TR/wcag/

**Belge statüsü:** Bu PRD, ürün kararlarını geliştirme başlamadan önce ortaklaştırmak için hazırlanmış uygulanabilir taslaktır. Fiyat, kapasite, mevzuat, retention ve performans başlıklarındaki hedefler test veya profesyonel inceleme gerektiren hipotezlerdir.
