/*
 * Story-only synthetic shell content (not exported from the package). No real workspace, person or
 * document data.
 */
import { Activity, BookOpen, CreditCard, Download, FileText, FolderOpen, Gauge, HelpCircle, LayoutDashboard, LifeBuoy, ListChecks, Settings, Users, Workflow, Zap } from "lucide-react";
import type { ReactElement, SVGProps } from "react";

import type { StoryLocale } from "./support";

export const SHELL_COPY = {
  tr: {
    skip: "Ana içeriğe geç",
    nav: "Çalışma alanı menüsü",
    open: "Menüyü aç",
    close: "Menüyü kapat",
    collapse: "Menüyü daralt",
    expand: "Menüyü genişlet",
    workspace: "Örnek Danışmanlık",
    workspaceHint: "Profesyonel çalışma alanı",
    title: "Koleksiyonlar",
    description: "Belge taleplerinizi tek yerden izleyin.",
    breadcrumb: "İçerik yolu",
    action: "Koleksiyon oluştur",
    empty: "Henüz koleksiyon yok",
    emptyBody: "İlk belge talebinizi oluşturarak başlayın.",
    user: "Hesap",
  },
  en: {
    skip: "Skip to main content",
    nav: "Workspace menu",
    open: "Open menu",
    close: "Close menu",
    collapse: "Collapse menu",
    expand: "Expand menu",
    workspace: "Example Consulting",
    workspaceHint: "Professional workspace",
    title: "Collections",
    description: "Track your document requests in one place.",
    breadcrumb: "Breadcrumb",
    action: "Create collection",
    empty: "No collections yet",
    emptyBody: "Start by creating your first document request.",
    user: "Account",
  },
} as const;

const NAV: Record<StoryLocale, [string, string, ReactElement<SVGProps<SVGSVGElement>>][]> = {
  tr: [
    ["dashboard", "Pano", <LayoutDashboard key="i" />],
    ["collections", "Koleksiyonlar", <FolderOpen key="i" />],
    ["reviews", "İncelemeler", <ListChecks key="i" />],
    ["contacts", "Kişiler", <Users key="i" />],
    ["templates", "Şablonlar", <FileText key="i" />],
    ["automation", "Otomasyon", <Zap key="i" />],
    ["activity", "Etkinlik", <Activity key="i" />],
    ["exports", "Dışa aktarımlar", <Download key="i" />],
    ["team", "Ekip", <Users key="i" />],
    ["billing", "Faturalama ve kullanım", <CreditCard key="i" />],
    ["settings", "Ayarlar", <Settings key="i" />],
    ["help", "Yardım ve destek", <HelpCircle key="i" />],
  ],
  en: [
    ["dashboard", "Dashboard", <LayoutDashboard key="i" />],
    ["collections", "Collections", <FolderOpen key="i" />],
    ["reviews", "Reviews", <ListChecks key="i" />],
    ["contacts", "Contacts", <Users key="i" />],
    ["templates", "Templates", <FileText key="i" />],
    ["automation", "Automation", <Zap key="i" />],
    ["activity", "Activity", <Activity key="i" />],
    ["exports", "Exports", <Download key="i" />],
    ["team", "Team", <Users key="i" />],
    ["billing", "Billing & usage", <CreditCard key="i" />],
    ["settings", "Settings", <Settings key="i" />],
    ["help", "Help & support", <HelpCircle key="i" />],
  ],
};

export const navItems = (locale: StoryLocale) => NAV[locale].map(([key, label, icon]) => ({ key, label, icon, href: `#${key}`, current: key === "collections" }));

export const OPS_NAV: Record<StoryLocale, [string, string, ReactElement<SVGProps<SVGSVGElement>>][]> = {
  tr: [
    ["dashboard", "Operasyon özeti", <Gauge key="i" />],
    ["workspaces", "Çalışma alanları", <BookOpen key="i" />],
    ["jobs", "İşler ve olaylar", <Workflow key="i" />],
    ["security", "Güvenlik ve denetim", <LifeBuoy key="i" />],
  ],
  en: [
    ["dashboard", "Operations overview", <Gauge key="i" />],
    ["workspaces", "Workspaces", <BookOpen key="i" />],
    ["jobs", "Jobs & incidents", <Workflow key="i" />],
    ["security", "Security & audit", <LifeBuoy key="i" />],
  ],
};
