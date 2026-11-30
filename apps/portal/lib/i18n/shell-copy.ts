import type { BusinessNavKey } from "../guards/navigation.ts";
import type { DenialReason } from "../guards/types.ts";
import type { Locale } from "./locales.ts";

/*
 * Interim TR/EN strings for the F05-T02 shells and access states only. F05-T03 owns the translation
 * catalog (resource keys, locale switching); these entries move into it unchanged. Denial texts follow
 * UX_Screen_Spec.md §09 (401/403/404/5xx) and never include ids, names or tokens.
 */
type DenialCopy = { title: string; body: string };

interface ShellCopy {
  skip: string;
  brand: string;
  workspaceNav: string;
  opsNav: string;
  openMenu: string;
  closeMenu: string;
  collapseMenu: string;
  expandMenu: string;
  opsMarker: string;
  recipientProduct: string;
  recipientFooter: string;
  roles: Record<"owner" | "admin" | "member" | "viewer", string>;
  nav: Record<BusinessNavKey, string>;
  opsNavItems: Record<"dashboard" | "workspaces" | "jobs" | "security", string>;
  placeholder: { workspaceTitle: string; workspaceBody: string; recipientTitle: string; recipientBody: string; opsTitle: string; opsBody: string };
  denied: Record<"business" | "recipient" | "ops", Record<Exclude<DenialReason, "not-found">, DenialCopy>>;
}

const TR: ShellCopy = {
  skip: "Ana içeriğe geç",
  brand: "DocRelay",
  workspaceNav: "Çalışma alanı menüsü",
  opsNav: "Operasyon menüsü",
  openMenu: "Menüyü aç",
  closeMenu: "Menüyü kapat",
  collapseMenu: "Menüyü daralt",
  expandMenu: "Menüyü genişlet",
  opsMarker: "Platform operasyonları",
  recipientProduct: "DocRelay güvenli belge talebi",
  recipientFooter: "Belgeleriniz yalnızca bu talebi gönderen kuruma iletilir.",
  roles: { owner: "Sahip", admin: "Yönetici", member: "Üye", viewer: "Görüntüleyici" },
  nav: {
    dashboard: "Pano",
    collections: "Koleksiyonlar",
    reviews: "İncelemeler",
    contacts: "Kişiler",
    templates: "Şablonlar",
    automation: "Otomasyon",
    activity: "Etkinlik",
    exports: "Dışa aktarımlar",
    team: "Ekip",
    billing: "Faturalama ve kullanım",
    settings: "Ayarlar",
    data: "Veri ve saklama",
    help: "Yardım ve destek",
  },
  opsNavItems: { dashboard: "Operasyon özeti", workspaces: "Çalışma alanları", jobs: "İşler ve olaylar", security: "Güvenlik ve denetim" },
  placeholder: {
    workspaceTitle: "Çalışma alanı",
    workspaceBody: "Bu alanın ekranları sonraki adımlarda eklenecek.",
    recipientTitle: "Belge talebi",
    recipientBody: "Talep ayrıntıları sonraki adımlarda eklenecek.",
    opsTitle: "Operasyon özeti",
    opsBody: "Operasyon panoları sonraki adımlarda eklenecek.",
  },
  denied: {
    business: {
      unauthenticated: { title: "Oturumunuz sona erdi", body: "Tekrar giriş yapın." },
      expired: { title: "Oturumunuz sona erdi", body: "Tekrar giriş yapın." },
      forbidden: { title: "Bu kaynağa erişemiyorsunuz", body: "Bu kaynağa erişemiyorsunuz veya artık mevcut değil." },
      unavailable: { title: "Erişim şu anda doğrulanamıyor", body: "İşlem tamamlanamadı. Durumu kontrol edip tekrar deneyin." },
    },
    recipient: {
      unauthenticated: { title: "Bağlantı doğrulanamadı", body: "Bağlantıyı yeniden açın veya talebi gönderen kuruma ulaşın." },
      expired: { title: "Bağlantının süresi doldu", body: "Bağlantıyı yeniden açın veya talebi gönderen kuruma ulaşın." },
      forbidden: { title: "Bu talebe erişemiyorsunuz", body: "Talebi gönderen kuruma ulaşın." },
      unavailable: { title: "Erişim şu anda doğrulanamıyor", body: "Bağlantı doğrulanmadan talep ayrıntıları gösterilmez. Daha sonra tekrar deneyin." },
    },
    ops: {
      unauthenticated: { title: "Operasyon oturumu gerekli", body: "Ayrı operasyon oturumuyla ve MFA ile giriş yapın." },
      expired: { title: "Operasyon oturumu sona erdi", body: "Ayrı operasyon oturumuyla ve MFA ile tekrar giriş yapın." },
      forbidden: { title: "Bu operasyon alanına erişemiyorsunuz", body: "Platform yetkiniz bu alan için yeterli değil." },
      unavailable: { title: "Erişim şu anda doğrulanamıyor", body: "İşlem tamamlanamadı. Durumu kontrol edip tekrar deneyin." },
    },
  },
};

const EN: ShellCopy = {
  skip: "Skip to main content",
  brand: "DocRelay",
  workspaceNav: "Workspace menu",
  opsNav: "Operations menu",
  openMenu: "Open menu",
  closeMenu: "Close menu",
  collapseMenu: "Collapse menu",
  expandMenu: "Expand menu",
  opsMarker: "Platform operations",
  recipientProduct: "DocRelay secure document request",
  recipientFooter: "Your documents are only shared with the organisation that sent this request.",
  roles: { owner: "Owner", admin: "Admin", member: "Member", viewer: "Viewer" },
  nav: {
    dashboard: "Dashboard",
    collections: "Collections",
    reviews: "Reviews",
    contacts: "Contacts",
    templates: "Templates",
    automation: "Automation",
    activity: "Activity",
    exports: "Exports",
    team: "Team",
    billing: "Billing & usage",
    settings: "Settings",
    data: "Data & retention",
    help: "Help & support",
  },
  opsNavItems: { dashboard: "Operations overview", workspaces: "Workspaces", jobs: "Jobs & incidents", security: "Security & audit" },
  placeholder: {
    workspaceTitle: "Workspace",
    workspaceBody: "The screens for this area are added in later steps.",
    recipientTitle: "Document request",
    recipientBody: "Request details are added in later steps.",
    opsTitle: "Operations overview",
    opsBody: "Operations dashboards are added in later steps.",
  },
  denied: {
    business: {
      unauthenticated: { title: "Your session has ended", body: "Please sign in again." },
      expired: { title: "Your session has ended", body: "Please sign in again." },
      forbidden: { title: "You can't access this resource", body: "You can't access this resource or it no longer exists." },
      unavailable: { title: "Access can't be verified right now", body: "The action could not be completed. Check the status and try again." },
    },
    recipient: {
      unauthenticated: { title: "The link could not be verified", body: "Open the link again or contact the organisation that sent the request." },
      expired: { title: "This link has expired", body: "Open the link again or contact the organisation that sent the request." },
      forbidden: { title: "You can't access this request", body: "Contact the organisation that sent the request." },
      unavailable: { title: "Access can't be verified right now", body: "Request details are not shown until the link is verified. Try again later." },
    },
    ops: {
      unauthenticated: { title: "Operations session required", body: "Sign in with the separate operations session and MFA." },
      expired: { title: "Operations session ended", body: "Sign in again with the separate operations session and MFA." },
      forbidden: { title: "You can't access this operations area", body: "Your platform permissions don't cover this area." },
      unavailable: { title: "Access can't be verified right now", body: "The action could not be completed. Check the status and try again." },
    },
  },
};

export function shellCopy(locale: Locale): ShellCopy {
  return locale === "tr" ? TR : EN;
}
