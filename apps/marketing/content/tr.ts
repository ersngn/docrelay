// Türkçe pazarlama metinleri. Yapı en.ts ile birebir aynı olmalıdır (tip ve testlerle denetlenir).
// Ürün geliştirme aşamasındadır: özellikler "planlanan" olarak anlatılır, fiyat/müşteri/sertifika iddiası yoktur.
import type { Dictionary } from "./en.ts";

const tr: Dictionary = {
  meta: {
    siteName: "DocRelay",
    previewNotice: "Önizleme sitesi · DocRelay geliştirme aşamasındadır; adı geçicidir",
    ogAlt: "DocRelay önizlemesi: belgeleri tek yerden toplayın",
    previewLabel: "Önizleme bildirimi",
  },
  common: {
    skipToContent: "Ana içeriğe geç",
    conceptLabel: "Konsept tasarım · örnek veriler",
    planned: "İlk beta için planlanıyor",
    getEarlyAccess: "Erken erişim formunu önizle",
    seeHowItWorks: "Nasıl çalıştığını görün",
    learnMore: "Daha fazla bilgi",
    breadcrumbHome: "Ana sayfa",
  },
  nav: {
    label: "Ana menü",
    features: "Özellikler",
    howItWorks: "Nasıl çalışır",
    useCases: "Kullanım alanları",
    security: "Güvenlik",
    earlyAccess: "Erken erişim",
    home: "DocRelay ana sayfa",
    openMenu: "Menüyü aç",
    closeMenu: "Menüyü kapat",
  },
  language: {
    otherName: "English",
    otherLabel: "View this page in English",
    otherCode: "EN",
  },
  pages: {
    home: {
      title: "DocRelay: evrak peşinde koşmayı bırakın",
      description:
        "DocRelay; müşterilerden, çalışanlardan ve tedarikçilerden belge talep etmeyi, toplamayı, incelemeyi ve takip etmeyi tek yerde yapabilmeniz için geliştiriliyor.",
    },
    features: {
      title: "İlk beta için planlanan özellikler",
      description:
        "Yeniden kullanılabilir talep şablonları, hesap gerektirmeyen alıcı bağlantısı, gerekçeli ret ile dosya incelemesi, hatırlatmalar ve takip: DocRelay'in yapması planlananlar.",
    },
    howItWorks: {
      title: "Nasıl çalışır",
      description:
        "Talep edin, yüklensin, inceleyin. Bir DocRelay talebinin ekibinizden alıcıya ve geri nasıl ilerleyeceğini görün.",
    },
    useCases: {
      title: "Sektörlerden bağımsız kullanım alanları",
      description:
        "Muhasebe, hukuk, İK, tedarik, gayrimenkul, vize, eğitim ve sigorta ekipleri belge toplar. Hepsi için sektörden bağımsız tek bir akış.",
    },
    security: {
      title: "Güvenlik yaklaşımı",
      description:
        "DocRelay belgeleri korumak için nasıl tasarlanıyor: çalışma alanı izolasyonu, özel depolama, erişim öncesi tarama ve tek talebe sınırlı alıcı bağlantıları. Durum ve sınırlar açıkça belirtilir.",
    },
    earlyAccess: {
      title: "Erken erişim ve kurucu müşteriler",
      description:
        "DocRelay kurucu müşteri listesi için planlanan erken erişim formunu önizleyin. Liste henüz açık değil; hiçbir bilgi toplanmaz ve ödeme alınmaz.",
    },
  },
  home: {
    hero: {
      eyebrow: "Peşinden koşmadan belge toplayın",
      title: "Evrak peşinde koşmayı bırakın. Belgeleri tek yerden toplayın.",
      titleLead: "Evrak peşinde koşmayı bırakın.",
      titleRest: "Belgeleri tek yerden toplayın.",
      lead: "DocRelay; müşterilerinden, çalışanlarından ve tedarikçilerinden dosya isteyen ekipler için geliştiriliyor. Tek ve net bir kontrol listesi gönderin, alıcılar hesap açmadan her cihazdan yüklesin, eksik olanı tam olarak görün.",
      status: "Geliştirme aşamasında. Ödeme alınmıyor.",
    },
    problem: {
      eyebrow: "Sorun",
      heading: "Belgeler, ihtiyaç duyduğunuz yer dışında her yere gelir.",
      lead: "Tek bir talep, dağınık bir mesaj zincirine dönüşür. Asıl kontrol listesi birinin aklında ya da bir tabloda durur; her hatırlatma elle yazılır.",
      before: "Bugün",
      after: "Tek bir taleple",
      channels: [
        { label: "E-posta ekleri", detail: "Yazışmalara dağılır, iletilir, adı değişir." },
        { label: "Mesajlaşma uygulamaları", detail: "Bağlamı olmayan evrak fotoğrafları." },
        { label: "Paylaşılan klasörler", detail: "Kimseye haber verilmeden yüklenir." },
        { label: "Elle yapılan hatırlatmalar", detail: "Zaten gelmiş belgeler için bile tekrarlanır." },
      ],
      resolution: [
        "Her alıcı için bir kez tanımlanan tek kontrol listesi",
        "Her öğenin görünür bir durumu",
        "Yalnızca eksikleri isteyen hatırlatmalar",
        "Reddedilen dosyalar için açık bir gerekçe",
      ],
    },
    workflow: {
      eyebrow: "Nasıl çalışır",
      heading: "Talep edin. Yüklensin. İnceleyin.",
      lead: "Her sektörde aynı üç adım. Her adım tek bir soruya göre tasarlanıyor: Hâlâ ne eksik?",
      steps: [
        {
          title: "Talep edin",
          body: "İhtiyacınız olan belge ve bilgileri seçin, zorunlu olanları işaretleyin, son tarihi belirleyin ve kişiye özel bağlantıyı gönderin.",
        },
        {
          title: "Yüklensin",
          body: "Alıcılar bağlantıyı telefondan ya da bilgisayardan açar, kendilerinden ne istendiğini görür ve hesap açmadan yükler.",
        },
        {
          title: "İnceleyin ve takip edin",
          body: "Her öğeyi kabul edin ya da gerekçesiyle reddedin. Hatırlatmalar otomatik gider ve yalnızca eksik kalanlardan bahseder.",
        },
      ],
    },
    preview: {
      eyebrow: "Ürün konsepti",
      heading: "Her talebin durumunu tek bakışta görün.",
      lead: "Tek bir talebin erken tasarımı. Her zorunlu öğenin kendi durumu vardır; kimse kontrol listesini gelen kutusundan yeniden çıkarmak zorunda kalmaz.",
      note: "Bu, örnek veriler içeren bir konsept tasarımdır; çalışan bir ürünün ekran görüntüsü değildir.",
    },
    useCases: {
      eyebrow: "Kullanım alanları",
      heading: "Belge toplayan her ekip için tek bir akış.",
      lead: "DocRelay sektörden bağımsızdır. Aşağıdakiler, farklı ekiplerin aynı talep, yükleme ve inceleme akışını nasıl kullanabileceğine dair örneklerdir.",
      cta: "Kullanım alanlarını inceleyin",
    },
    security: {
      eyebrow: "Güvenlik yaklaşımı",
      heading: "Baştan hassas belgeler için tasarlanıyor.",
      lead: "Güvenlik, sonradan eklenen bir katman değil, mimarinin parçası. Henüz bağımsız olarak denetlenmedi ve bunu açıkça söylüyoruz.",
      points: [
        "Her çalışma alanının verisi birbirinden ayrı tutulacak şekilde tasarlanıyor",
        "Dosyalar özel depolamada tutulacak",
        "Yüklenen dosyalar kimse açmadan önce taranacak",
        "Alıcı bağlantıları yalnızca ilgili talebi açacak, süresi dolabilecek ve iptal edilebilecek şekilde tasarlanıyor",
      ],
      cta: "Güvenlik yaklaşımımızı okuyun",
    },
    faq: {
      heading: "Sık sorulan sorular",
      items: [
        {
          q: "DocRelay'i bugün kullanabilir miyim?",
          a: "Henüz değil. DocRelay geliştirme aşamasındadır ve bu site bir önizlemedir. Erken erişim listesi henüz açık değil; bu site yalnızca planlanan formu önizler.",
        },
        {
          q: "Alıcıların hesap açması gerekecek mi?",
          a: "Hayır. Planlanan tasarımda her alıcı, yalnızca kendi talebini açan kişiye özel ve güvenli bir bağlantı alır. Telefondan ya da bilgisayardan yükleme yapabilir.",
        },
        {
          q: "DocRelay hangi sektörler için?",
          a: "Başkalarından belge isteyen her ekip için: muhasebe, hukuk, İK, tedarikçi yönetimi, gayrimenkul, vize ve taşınma hizmetleri, eğitim, sigorta ve daha fazlası. Ürün sektörden bağımsızdır; sektöre özel modül yoktur.",
        },
        {
          q: "Kurucu müşteri listesine katılmak ücretli mi?",
          a: "Hayır. Şu anda ödeme alınmıyor. Başvuru, ürün erişimi veya indirim garantisi sağlamaz; bir sözleşme ya da rezervasyon değildir.",
        },
        {
          q: "Erken erişim formuna yazdıklarıma ne oluyor?",
          a: "Hiçbir şey tarayıcınızdan çıkmaz. Form bir önizlemedir: girdilerinizi kontrol eder ancak gönderilmez ve saklanmaz. Gerçek kayıt, aydınlatma metnimiz ve veri işleme süreçlerimiz incelendikten sonra açılacaktır.",
        },
        {
          q: "DocRelay sertifikalı ya da denetlenmiş mi?",
          a: "Hayır. Bağımsız bir güvenlik denetimi veya sertifikasyon tamamlanmadı. Güvenlik sayfamız, ürünün ne yapmak üzere tasarlandığını ve nelerin henüz beklediğini anlatır.",
        },
        {
          q: "Bulut depolamamızın veya belge yönetim sistemimizin yerini alacak mı?",
          a: "Hayır. DocRelay belge talep etmeye, toplamaya ve kontrol etmeye odaklanır. Hâlihazırda kullandığınız depolama ve iş araçlarıyla birlikte çalışacak şekilde tasarlanıyor.",
        },
      ],
    },
  },
  preview: {
    windowTitle: "Talep",
    title: "Tedarikçi kayıt dosyası",
    recipient: "Örnek Tedarik A.Ş.",
    recipientLabel: "Alıcı",
    due: "Son tarihe 5 gün var",
    progress: "4 zorunlu öğeden 1'i kabul edildi",
    reminder: "Sonraki hatırlatma yalnızca açık kalan 3 öğeyi ister",
    statuses: {
      accepted: "Kabul edildi",
      review: "İnceleme bekliyor",
      rejected: "Düzeltme gerekli",
      pending: "Yükleme bekleniyor",
    },
    items: [
      { name: "Vergi levhası", status: "accepted", note: "İnceleyen tarafından kabul edildi" },
      { name: "İmzalı tedarikçi sözleşmesi", status: "review", note: "Yüklendi, inceleme bekliyor" },
      { name: "Banka hesap yazısı", status: "rejected", note: "Gerekçe: 2. sayfa eksik" },
      { name: "Sigorta poliçesi", status: "pending", note: "Henüz yüklenmedi" },
    ],
  },
  features: {
    hero: {
      eyebrow: "Özellikler",
      title: "Bir belge talebinin ihtiyaç duyduğu her şey. Fazlası değil.",
      lead: "Bunlar ilk DocRelay betası için planlanan yeteneklerdir. Şu anda geliştiriliyorlar; hiçbiri henüz kullanıma açık değil.",
    },
    statusNote: "Durum: ilk beta için planlanıyor. Ayrıntılar, ilk kullanıcılarla yapacağımız testlere göre değişebilir.",
    groups: [
      {
        title: "Talepler ve şablonlar",
        items: [
          { title: "Yeniden kullanılabilir şablonlar", body: "Kontrol listesini (dosyalar, kısa yanıtlar, tarihler, seçimler) bir kez tanımlayın, her yeni talepte tekrar kullanın." },
          { title: "Zorunlu ve isteğe bağlı öğeler", body: "Neyin zorunlu olduğunu işaretleyin, her öğeye açıklama ekleyin ve son tarih belirleyin." },
          { title: "Toplu talepler", body: "Aynı kontrol listesini birçok alıcıya gönderin. Her alıcı ayrı ve kendine özel bir talep alır." },
        ],
      },
      {
        title: "Alıcı deneyimi",
        items: [
          { title: "Hesap gerekmez", body: "Alıcılar kişiye özel bir bağlantı açar ve yalnızca kendilerinden isteneni görür." },
          { title: "Her cihazda çalışır", body: "Dosya seçin ya da telefon kamerasını kullanın, ilerlemeyi görün, daha sonra dönüp tamamlayın." },
          { title: "Türkçe ve İngilizce", body: "Alıcılar arayüz dilini değiştirebilir; sizin yazdığınız öğe başlıkları otomatik çevrilmez." },
        ],
      },
      {
        title: "İnceleme ve yeniden yükleme",
        items: [
          { title: "Öğe bazında kabul veya ret", body: "Her dosyayı ayrı inceleyin. Ret için alıcının okuyabileceği bir gerekçe zorunludur." },
          { title: "Sorunsuz yeniden yükleme", body: "Düzeltilmiş yükleme yeni bir sürüm olur; önceki sürümler saklama politikanıza göre korunur." },
          { title: "Yalnızca tümü kabul edildiğinde tamamlanır", body: "Tüm zorunlu öğeler kabul edilmeden talep tamamlandı olarak işaretlenmez." },
        ],
      },
      {
        title: "Hatırlatmalar ve takip",
        items: [
          { title: "Otomatik hatırlatmalar", body: "Son tarih etrafında değiştirebileceğiniz varsayılan bir takvim. Hatırlatmalar yalnızca açık öğeleri listeler." },
          { title: "Net durum görünümü", body: "Aktif, geciken ve inceleme bekleyen talepleri görün, filtreleyin ve neyin kimde takıldığını bulun." },
          { title: "Etkinlik geçmişi", body: "Davetlerin, yüklemelerin, incelemelerin ve indirmelerin ekibinizin sonradan kontrol edebilmesi için kaydedilmesi planlanıyor." },
        ],
      },
      {
        title: "Ekip ve dışa aktarma",
        items: [
          { title: "Çalışma alanları ve roller", body: "Kimin talep oluşturabileceğini, inceleyebileceğini ve indirebileceğini belirleyen rollerle ekip arkadaşlarınızı davet edin." },
          { title: "Kişiler ve içe aktarma", body: "Alıcıları tek yerde tutun, gruplayın ve CSV dosyasından içe aktarın." },
          { title: "Düzenli dışa aktarma", body: "Bir talebin ya da toplu gönderimin kabul edilen dosyalarını düzenli bir arşiv olarak dışa aktarın." },
        ],
      },
    ],
    notIncluded: {
      heading: "İlk sürümde olmayacaklar",
      lead: "İlk betayı odaklı tutmak için bunlar bilinçli olarak kapsam dışında. Bunları mevcutmuş gibi göstermeyeceğiz.",
      items: [
        "Yapay zekâ ile belge sınıflandırma veya OCR",
        "WhatsApp veya SMS ile gönderim",
        "Elektronik imza",
        "Yerel iOS ve Android uygulamaları",
        "Kurumsal tek oturum açma (SSO)",
        "Sektöre özel entegrasyonlar",
      ],
    },
  },
  howItWorks: {
    hero: {
      eyebrow: "Nasıl çalışır",
      title: "Talepten kabul edilen dosyaya, üç adımda.",
      lead: "Bir DocRelay talebinin nasıl çalışması planlanıyor: Ekibiniz bir kez kurar; alıcı yalnızca kendisini ilgilendireni görür.",
    },
    steps: [
      {
        label: "1. adım",
        title: "Talebi oluşturun",
        body: "Bir şablondan ya da boş bir listeden başlayın. Her öğe bir dosya, kısa veya uzun bir yanıt, sayı, tarih ya da seçim olabilir.",
        points: [
          "Her öğeyi zorunlu veya isteğe bağlı olarak işaretleyin",
          "Açıklama ve kabul edilen dosya türlerini ekleyin",
          "Son tarih ve sorumlu ekip arkadaşını belirleyin",
          "Tek bir alıcıya ya da aynı anda birçok alıcıya gönderin",
        ],
      },
      {
        label: "2. adım",
        title: "Alıcı yükler",
        body: "Alıcı, kişiye özel bağlantı içeren bir e-posta alır. Bağlantı yalnızca onun talebini açar; her cihazda, hesap açmadan.",
        points: [
          "Ne istendiğini ve nedenini gösteren net bir liste",
          "Dosyalardan ya da telefon kamerasından yükleme",
          "İlerleme kaydedilir; daha sonra dönüp tamamlayabilir",
          "Hassas talepler için isteğe bağlı e-posta kodu",
        ],
      },
      {
        label: "3. adım",
        title: "İnceleyin, hatırlatın, tamamlayın",
        body: "Dosyaların, ekibiniz açmadan önce güvenlik kontrolünden geçmesi planlanıyor. Ardından her öğeyi incelersiniz; takibi DocRelay'in üstlenmesi hedefleniyor.",
        points: [
          "Kabul edin ya da alıcının göreceği bir gerekçeyle reddedin",
          "Düzeltilen dosyalar yeni bir sürüm olarak gelir",
          "Hatırlatmalar yalnızca açık kalanlardan bahseder",
          "İş bittiğinde kabul edilen dosyaları dışa aktarın",
        ],
      },
    ],
    roles: {
      heading: "Talebin iki tarafı için de tasarlanıyor",
      items: [
        { title: "Ekibiniz için", body: "Neyin istendiğini, neyin geldiğini ve her talebi neyin beklettiğini, listeyi e-postadan yeniden kurmadan tek yerde görün." },
        { title: "Alıcılar için", body: "Yeni hesap yok, tahmin yok. Tek bir sayfa neyin gerektiğini, neyin kabul edildiğini ve neyin yeniden denenmesi gerektiğini söyler." },
      ],
    },
    reminders: {
      heading: "İnsanların zamanına saygı duyan hatırlatmalar",
      body: "Planlanan varsayılan ayar; son tarihten önce, son gün ve sonrasında birer hatırlatma gönderir. Bu takvimi değiştirebilirsiniz. Talep tamamlandığında ya da iptal edildiğinde hatırlatmaların durması ve incelemenizi bekleyen öğelerin alıcıdan yeniden istenmemesi planlanıyor.",
    },
  },
  useCases: {
    hero: {
      eyebrow: "Kullanım alanları",
      title: "Belge toplayan her ekibin sorunu aynı.",
      lead: "DocRelay sektörden bağımsız tek bir akış kullanır. Bu örnekler, farklı ekiplerin taleplerini nasıl kurabileceğini gösterir; sektöre özel modül yoktur.",
    },
    documentsLabel: "Örnek talepler",
    items: [
      { title: "Muhasebe ve mali müşavirlik", who: "Müşterilerinden aylık ve yıl sonu kayıtlarını toplayan büro ve firmalar.", documents: ["Banka ekstreleri", "Faturalar ve fişler", "Bordro özetleri"] },
      { title: "Hukuk hizmetleri", who: "Bir dosya için delil ve kimlik belgesi toplayan bürolar.", documents: ["Kimlik belgeleri", "İmzalı vekâlet ve sözleşmeler", "Destekleyici belgeler"] },
      { title: "İK ve işe alım", who: "Yeni çalışanlar için sözleşme ve özlük dosyası hazırlayan İK ekipleri.", documents: ["İmzalı iş sözleşmesi", "Diploma örnekleri", "Banka bilgi formu"] },
      { title: "Tedarikçi yönetimi", who: "Tedarikçileri değerlendiren ve yenileyen satın alma ekipleri.", documents: ["Vergi levhası", "Sigorta poliçesi", "Kalite belgeleri"] },
      { title: "Gayrimenkul ve kiralama", who: "Kiracı ve alıcı belgelerini kontrol eden emlak ofisleri ve yöneticiler.", documents: ["Gelir belgesi", "Kimlik belgeleri", "Kefil formları"] },
      { title: "Vize ve taşınma", who: "Müşterileri adına başvuru hazırlayan danışmanlar.", documents: ["Pasaport fotokopisi", "Fotoğraflar", "Davet mektupları"] },
      { title: "Eğitim ve kabul", who: "Başvuru dosyalarını bir araya getiren okullar ve programlar.", documents: ["Not dökümleri", "Referans mektupları", "Dil belgeleri"] },
      { title: "Sigorta", who: "Destekleyici belge toplayan acenteler ve hasar uzmanları.", documents: ["Hasar formları", "Hasar fotoğrafları", "Onarım teklifleri"] },
    ],
    closing: {
      heading: "Süreciniz farklı mı görünüyor?",
      body: "Başkalarından belge istiyorsanız aynı adımlar geçerlidir. Erken erişim listesi açıldığında bize sürecinizden bahsedebileceksiniz.",
    },
  },
  security: {
    hero: {
      eyebrow: "Güvenlik yaklaşımı",
      title: "İnsanların e-postayla göndermek istemediği belgeler için.",
      lead: "Pasaportlar, sözleşmeler, faturalar, banka yazıları: DocRelay'in tasarlandığı dosyalar çoğunlukla hassastır. Bunun için nasıl tasarladığımızı ve henüz nelerin tamamlanmadığını burada anlatıyoruz.",
    },
    status: {
      title: "Güncel durum",
      body: "DocRelay geliştirme aşamasındadır. Aşağıdaki önlemler ürünün tasarımını anlatır. Henüz bağımsız olarak denetlenmedi veya test edilmedi; herhangi bir sertifikaya sahip değildir.",
    },
    principlesHeading: "DocRelay nasıl tasarlanıyor",
    principles: [
      { title: "Çalışma alanı izolasyonu", body: "Her kuruluşun kendi çalışma alanında çalışması planlanıyor. Tasarımda erişim her istekte kontrol edilecek ve veriler veritabanı düzeyinde ayrılacak. Bu sınırı aşmayı deneyen otomatik testler planın parçasıdır." },
      { title: "Özel dosya depolama", body: "Dosyaların herkese açık alanlarda değil, özel ve sürümlü depolamada tutulması planlanıyor. İndirmeler, yetki yeniden kontrol edildikten sonra verilecek kısa ömürlü bağlantılarla yapılacak." },
      { title: "Erişimden önce tarama", body: "Her yüklemenin, türü doğrulanana ve zararlı yazılım taraması tamamlanana kadar bekletilmesi planlanıyor. Tasarım gereği o zamana kadar kimse önizleyemeyecek veya indiremeyecek." },
      { title: "Tek talebe sınırlı alıcı bağlantıları", body: "Alıcı bağlantısının tek bir talebi açması planlanıyor. Bağlantıların süresinin dolabilmesi ve iptal edilebilmesi, hassas taleplerde ise tek kullanımlık e-posta kodu istenebilmesi hedefleniyor." },
      { title: "Etkinlik kayıtları", body: "Davet, yükleme, inceleme, indirme ve rol değişikliği gibi önemli işlemlerin, gereksiz kişisel veri tutulmadan kaydedilmesi planlanıyor." },
      { title: "Veri minimizasyonu", body: "E-postaların belge içeriği taşımaması, belge adları ile e-posta adreslerinin analitik verilere girmemesi planlanıyor. Müşteri belgelerini yapay zekâ modellerinin eğitimi için kullanmayı planlamıyoruz." },
    ],
    notClaimed: {
      heading: "İddia etmediklerimiz",
      items: [
        "Bağımsız bir güvenlik denetimi veya sızma testi tamamlanmadı.",
        "DocRelay'in herhangi bir güvenlik sertifikası yoktur.",
        "KVKK, GDPR veya diğer mevzuata uygunluk henüz bağımsız olarak değerlendirilmedi.",
        "Barındırma bölgesi ve varsayılan veri saklama süreleri henüz belirlenmedi.",
      ],
    },
    contact: {
      heading: "Güvenlik endişesi bildirme",
      body: "Genel kullanıma açılmadan önce ayrı bir güvenlik iletişim kanalı ve bildirim süreci yayımlanacaktır.",
    },
  },
  earlyAccess: {
    hero: {
      eyebrow: "Erken erişim",
      title: "DocRelay'i kullanıma açılmadan önce birlikte şekillendirin.",
      lead: "Her hafta belge toplayan, DocRelay'i erkenden denemek ve neyin işe yaradığını bize anlatmak isteyen ekipler arıyoruz.",
    },
    benefits: {
      heading: "Liste açıldığında katılmanın anlamı ne olabilir",
      lead: "Planlar değişebilir. Aşağıdakilerin hiçbiri bir söz veya hak değildir.",
      items: [
        "Beta erişimi açıldığında listedeki ekipleri önce davet edebiliriz.",
        "Ürünü şekillendirecek geri bildirimleriniz istenebilir.",
        "İzin verirseniz gelişmelerle ilgili bilgi paylaşabiliriz.",
      ],
    },
    privacy: {
      heading: "Verileriniz hakkında",
      items: [
        "Bu form bir önizlemedir. Hiçbir bilgi gönderilmez ve saklanmaz.",
        "Gerçek kayıt, aydınlatma metnimiz ve veri işleme süreçlerimiz incelendikten sonra açılacaktır.",
        "Ürün güncellemesi e-postaları her zaman ayrı ve isteğe bağlı bir tercih olacaktır.",
      ],
    },
  },
  founding: {
    eyebrow: "Kurucu müşteriler",
    heading: "Kurucu müşteri programımızı keşfedin",
    body: "DocRelay, işletmelerin belge taleplerini, dosya teslimlerini ve inceleme süreçlerini tek yerden yönetmesine yardımcı olmak için geliştiriliyor. Beta erişimi hazır olduğunda bir kurucu müşteri programı açmayı planlıyoruz. Kayıtlar henüz açık değil; bu sitedeki form yalnızca etkileşimli bir önizlemedir.",
    cta: "Erken erişim formunu önizle",
    previewStatus: "Önizlemeye girdiğiniz bilgiler gönderilmez veya saklanmaz.",
    disclaimer: "Şu anda ödeme alınmıyor. Başvuru, ürün erişimi veya indirim garantisi sağlamaz.",
  },
  form: {
    heading: "Erken erişim formu önizlemesi",
    previewBanner: "Önizleme formu: girdiler tarayıcınızda kontrol edilir, ancak gönderilmez ve saklanmaz.",
    optional: "isteğe bağlı",
    required: "zorunlu",
    fields: {
      email: { label: "İş e-postası", hint: "Kayıtlar açıldığında erken erişim hakkında sizinle iletişim kurmak için, ürün güncellemeleri için ise yalnızca aşağıda izin verirseniz kullanılacaktır." },
      organization: { label: "Kuruluş" },
      country: { label: "Ülke" },
      role: { label: "Göreviniz" },
      useCase: { label: "Hangi belgeleri topluyorsunuz?", hint: "Kişileri değil, süreci anlatın. Lütfen kişisel veya gizli bilgi yazmayın." },
      consent: { label: "Ara sıra ürün güncellemelerini e-postayla almak istiyorum.", hint: "Ayrı ve isteğe bağlıdır. Her güncelleme e-postasında abonelikten çıkma imkânı bulunacaktır." },
      website: { label: "Bu alanı boş bırakın" },
    },
    submit: "Girdilerimi kontrol et (önizleme, hiçbir şey gönderilmez)",
    submitting: "Kontrol ediliyor…",
    errors: {
      summaryTitle: "Lütfen şunları düzeltin:",
      required: "İş e-postanızı girin.",
      invalidEmail: "E-posta adresini ad@ornek.com biçiminde girin.",
      tooLong: "En fazla {max} karakter kullanın.",
      rejected: "Bu giriş kabul edilemedi. Lütfen tekrar deneyin.",
    },
    success: {
      title: "Önizleme tamamlandı: hiçbir şey gönderilmedi",
      body: "Girdiğiniz bilgiler doğrulamadan geçti, ancak gönderilmedi ve saklanmadı. Erken erişim kaydı, gizlilik incelememizden sonra açılacaktır.",
      reset: "Formu yeniden açın",
    },
    privacyNote: "Aydınlatma metni ve veri sorumlusu bilgileri hazırlanıyor; gerçek veri toplanmadan önce yayımlanacaktır.",
  },
  footer: {
    tagline: "Belgeleri tek yerden talep edin, toplayın, inceleyin ve takip edin.",
    status: "Geliştirme aşamasında. DocRelay adı geçicidir.",
    productHeading: "Ürün",
    companyHeading: "Bilgi",
    privacy: "Aydınlatma metni: hazırlanıyor",
    legal: "Bu sitede ödeme alınmaz.",
    preview: "Önizleme sürümü; arama motorlarında dizinlenmez.",
  },
  notFound: {
    title: "Sayfa bulunamadı",
    body: "Aradığınız sayfa yok ya da taşınmış.",
    back: "Ana sayfaya dönün",
  },
};

export default tr;
