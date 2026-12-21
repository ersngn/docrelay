import type { AuditActionCode, AuditActorType, AuditOutcome, AuditResourceType } from "../../activity/catalog.ts";
import type { Locale } from "../locales.ts";

/*
 * BUS-14 activity page (U01-T02; design §5.7, OD-U01-11). Read only. Actor wording never claims current membership: the
 * signed-in user is "You"; anyone else is a neutral label for the actor type plus the opaque id (no "member", "teammate"
 * or "current member"). Every allow-listed action code has a label; an unknown code gets the generic fallback.
 */
const en = {
  documentTitle: "Activity",
  heading: "Activity",
  intro: "Changes recorded in this workspace: what was done, by whom and when. Entries cannot be changed.",
  filters: {
    label: "Filter activity",
    action: "Action",
    allActions: "All actions",
    from: "From",
    to: "To",
    datesHint: "Days in the workspace time zone ({timeZone}).",
    apply: "Apply filters",
    clear: "Clear filters",
    invalidDate: "Enter a valid date.",
    invalidRange: "The start date must be on or before the end date.",
  },
  list: {
    label: "Activity log",
    columns: { time: "Time", actor: "Actor", action: "Action", resource: "Resource", outcome: "Outcome", correlation: "Correlation ID" },
    loading: "Loading activity…",
    loadingMore: "Loading more…",
    loadMore: "Show more",
    refresh: "Refresh",
    shown: { one: "{count} entry shown", other: "{count} entries shown" },
  },
  actor: {
    you: "You",
    types: { user: "User", recipient: "Recipient", system: "System", platform_admin: "Platform administrator" } satisfies Record<AuditActorType, string>,
    none: "—",
    fullId: "Full actor ID",
  },
  resource: {
    types: {
      workspace: "Workspace",
      workspace_settings: "Workspace settings",
      contact: "Contact",
      template: "Template",
      "template-version": "Template version",
    } satisfies Record<AuditResourceType, string>,
    fallback: "Resource",
    fullId: "Full resource ID",
  },
  actions: {
    "workspace.created": "Workspace created",
    "workspace.updated": "Workspace updated",
    "workspace.settings_updated": "Workspace settings updated",
    "contact.created": "Contact created",
    "contact.updated": "Contact updated",
    "contact.archived": "Contact archived",
    "contact.restored": "Contact restored",
    "template.created": "Template created",
    "template.metadata_updated": "Template details updated",
    "template.draft_created": "Template draft created",
    "template.fields_replaced": "Template fields updated",
    "template.published": "Template version published",
    "template.archived": "Template archived",
    "template.duplicated": "Template duplicated",
  } satisfies Record<AuditActionCode, string>,
  actionFallback: "Other action",
  outcomes: { success: "Success", denied: "Denied", failure: "Failed" } satisfies Record<AuditOutcome, string>,
  reason: "Reason: {code}",
  correlation: {
    copy: "Copy correlation ID {id}",
    copied: "Correlation ID copied.",
    copyFailed: "The ID could not be copied. Select it and copy it manually.",
  },
  empty: {
    firstTitle: "No activity yet",
    firstBody: "Changes to the workspace, its contacts and its templates appear here shortly after they are made.",
    noResultsTitle: "No activity matches these filters",
    noResultsBody: "Change or clear the filters to see more.",
  },
  failures: {
    loadFailed: "Activity could not be loaded.",
    loadMoreFailed: "More activity could not be loaded.",
    forbidden: "You no longer have access to this workspace's activity.",
    retry: "Try again",
  },
};

export type ActivityMessages = typeof en;

const tr: ActivityMessages = {
  documentTitle: "Etkinlik",
  heading: "Etkinlik",
  intro: "Bu çalışma alanında kaydedilen değişiklikler: ne yapıldı, kim yaptı ve ne zaman. Kayıtlar değiştirilemez.",
  filters: {
    label: "Etkinliği filtrele",
    action: "İşlem",
    allActions: "Tüm işlemler",
    from: "Başlangıç",
    to: "Bitiş",
    datesHint: "Günler çalışma alanının saat dilimindedir ({timeZone}).",
    apply: "Filtreleri uygula",
    clear: "Filtreleri temizle",
    invalidDate: "Geçerli bir tarih girin.",
    invalidRange: "Başlangıç tarihi bitiş tarihinden sonra olamaz.",
  },
  list: {
    label: "Etkinlik kaydı",
    columns: { time: "Zaman", actor: "Yapan", action: "İşlem", resource: "Kaynak", outcome: "Sonuç", correlation: "Correlation ID" },
    loading: "Etkinlik yükleniyor…",
    loadingMore: "Daha fazlası yükleniyor…",
    loadMore: "Daha fazla göster",
    refresh: "Yenile",
    shown: { one: "{count} kayıt gösteriliyor", other: "{count} kayıt gösteriliyor" },
  },
  actor: {
    you: "Siz",
    types: { user: "Kullanıcı", recipient: "Alıcı", system: "Sistem", platform_admin: "Platform yöneticisi" },
    none: "—",
    fullId: "Yapanın tam kimliği",
  },
  resource: {
    types: {
      workspace: "Çalışma alanı",
      workspace_settings: "Çalışma alanı ayarları",
      contact: "Kişi",
      template: "Şablon",
      "template-version": "Şablon sürümü",
    },
    fallback: "Kaynak",
    fullId: "Kaynağın tam kimliği",
  },
  actions: {
    "workspace.created": "Çalışma alanı oluşturuldu",
    "workspace.updated": "Çalışma alanı güncellendi",
    "workspace.settings_updated": "Çalışma alanı ayarları güncellendi",
    "contact.created": "Kişi oluşturuldu",
    "contact.updated": "Kişi güncellendi",
    "contact.archived": "Kişi arşivlendi",
    "contact.restored": "Kişi geri yüklendi",
    "template.created": "Şablon oluşturuldu",
    "template.metadata_updated": "Şablon bilgileri güncellendi",
    "template.draft_created": "Şablon taslağı oluşturuldu",
    "template.fields_replaced": "Şablon alanları güncellendi",
    "template.published": "Şablon sürümü yayımlandı",
    "template.archived": "Şablon arşivlendi",
    "template.duplicated": "Şablon çoğaltıldı",
  },
  actionFallback: "Diğer işlem",
  outcomes: { success: "Başarılı", denied: "Reddedildi", failure: "Başarısız" },
  reason: "Neden: {code}",
  correlation: {
    copy: "Correlation ID'yi kopyala: {id}",
    copied: "Correlation ID kopyalandı.",
    copyFailed: "Kimlik kopyalanamadı. Seçip elle kopyalayın.",
  },
  empty: {
    firstTitle: "Henüz etkinlik yok",
    firstBody: "Çalışma alanında, kişilerde ve şablonlarda yapılan değişiklikler kısa süre içinde burada görünür.",
    noResultsTitle: "Bu filtrelere uyan etkinlik yok",
    noResultsBody: "Daha fazlasını görmek için filtreleri değiştirin veya temizleyin.",
  },
  failures: {
    loadFailed: "Etkinlik yüklenemedi.",
    loadMoreFailed: "Daha fazla etkinlik yüklenemedi.",
    forbidden: "Bu çalışma alanının etkinliğine artık erişiminiz yok.",
    retry: "Tekrar dene",
  },
};

export const activity: Record<Locale, ActivityMessages> = { en, tr };
