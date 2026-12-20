import type { BusinessNavKey } from "../../guards/navigation.ts";
import type { MembershipRole } from "../../guards/types.ts";
import type { Locale } from "../locales.ts";

/* Business, recipient and ops shell chrome (F05-T02 strings, migrated unchanged). Server-side only. */
const en = {
  workspaceNav: "Workspace menu",
  opsNav: "Operations menu",
  openMenu: "Open menu",
  closeMenu: "Close menu",
  collapseMenu: "Collapse menu",
  expandMenu: "Expand menu",
  opsMarker: "Platform operations",
  signOut: "Sign out",
  signOutFailed: "We couldn't sign you out. Try again.",
  account: "Account security",
  roles: { owner: "Owner", admin: "Admin", member: "Member", viewer: "Viewer" } satisfies Record<MembershipRole, string>,
  nav: {
    home: "Home",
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
  } satisfies Record<BusinessNavKey, string>,
  opsNavItems: { dashboard: "Operations overview", workspaces: "Workspaces", jobs: "Jobs & incidents", security: "Security & audit" },
};

export type ShellMessages = typeof en;

const tr: ShellMessages = {
  workspaceNav: "Çalışma alanı menüsü",
  opsNav: "Operasyon menüsü",
  openMenu: "Menüyü aç",
  closeMenu: "Menüyü kapat",
  collapseMenu: "Menüyü daralt",
  expandMenu: "Menüyü genişlet",
  opsMarker: "Platform operasyonları",
  signOut: "Oturumu kapat",
  signOutFailed: "Oturumunuz kapatılamadı. Tekrar deneyin.",
  account: "Hesap güvenliği",
  roles: { owner: "Sahip", admin: "Yönetici", member: "Üye", viewer: "Görüntüleyici" },
  nav: {
    home: "Ana sayfa",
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
};

export const shell: Record<Locale, ShellMessages> = { tr, en };
