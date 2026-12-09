"use client";

import { AppShell } from "@docrelay/ui/app-shell";
import { SideNav } from "@docrelay/ui/side-nav";
import { Activity, CreditCard, Database, Download, FileText, FolderOpen, HelpCircle, LayoutDashboard, ListChecks, Settings, UserRound, Users, Zap } from "lucide-react";
import Link from "next/link";
import { usePathname } from "next/navigation";
import type { ReactElement, ReactNode, SVGProps } from "react";

import type { BusinessNavItem, BusinessNavKey } from "../lib/guards/navigation.ts";
import type { WorkspaceMembership } from "../lib/guards/types.ts";
import type { Locale } from "../lib/i18n/locales.ts";
import type { CommonMessages } from "../lib/i18n/messages/common.ts";
import type { ShellMessages } from "../lib/i18n/messages/shell.ts";
import { LocaleSwitch } from "./LocaleSwitch.tsx";
import { SignOutButton } from "./auth/SignOutButton.tsx";

const ICONS: Record<BusinessNavKey, ReactElement<SVGProps<SVGSVGElement>>> = {
  dashboard: <LayoutDashboard />,
  collections: <FolderOpen />,
  reviews: <ListChecks />,
  contacts: <UserRound />,
  templates: <FileText />,
  automation: <Zap />,
  activity: <Activity />,
  exports: <Download />,
  team: <Users />,
  billing: <CreditCard />,
  settings: <Settings />,
  data: <Database />,
  help: <HelpCircle />,
};

/*
 * Business workspace shell. Receives only the verified membership of THIS workspace from the server
 * guard; navigation items were already filtered by role on the server (presentation only). Labels
 * come from the server as props, so the translation catalog is not bundled for the browser.
 */
export function BusinessShell({
  locale,
  common,
  shell,
  workspace,
  items,
  children,
}: {
  locale: Locale;
  common: Pick<CommonMessages, "brand" | "skip">;
  shell: Pick<ShellMessages, "workspaceNav" | "openMenu" | "closeMenu" | "collapseMenu" | "expandMenu" | "roles" | "nav" | "signOut" | "signOutFailed">;
  workspace: WorkspaceMembership;
  items: readonly BusinessNavItem[];
  children: ReactNode;
}) {
  const pathname = usePathname();
  const base = `/${locale}/w/${workspace.workspaceId}`;
  const navItems = items.map((item) => {
    const href = `${base}${item.path}`;
    return { key: item.key, label: shell.nav[item.key], href, icon: ICONS[item.key], current: pathname === href || pathname.startsWith(`${href}/`) };
  });
  return (
    <AppShell
      skipLinkLabel={common.skip}
      navigationLabel={shell.workspaceNav}
      openNavigationLabel={shell.openMenu}
      closeNavigationLabel={shell.closeMenu}
      collapseNavigationLabel={shell.collapseMenu}
      expandNavigationLabel={shell.expandMenu}
      brand={<span className="type-section">{common.brand}</span>}
      headerContent={
        <div className="flex items-center gap-2">
          <LocaleSwitch locale={locale} />
          <SignOutButton locale={locale} label={shell.signOut} failedText={shell.signOutFailed} size="sm" />
        </div>
      }
      navigationHeader={
        // Workspace-switcher slot (W01 adds switching). Shows only the verified workspace.
        <div className="rounded-dr-md bg-dr-subtle px-3 py-2">
          <p className="type-label [overflow-wrap:anywhere]">{workspace.name}</p>
          <p className="type-caption text-dr-muted">{shell.roles[workspace.role]}</p>
        </div>
      }
      navigation={<SideNav items={navItems} linkComponent={Link} />}
    >
      {children}
    </AppShell>
  );
}
