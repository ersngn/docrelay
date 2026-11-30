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
import { shellCopy } from "../lib/i18n/shell-copy.ts";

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
 * guard; navigation items were already filtered by role on the server (presentation only).
 */
export function BusinessShell({ locale, workspace, items, children }: { locale: Locale; workspace: WorkspaceMembership; items: readonly BusinessNavItem[]; children: ReactNode }) {
  const copy = shellCopy(locale);
  const pathname = usePathname();
  const base = `/${locale}/w/${workspace.workspaceId}`;
  const navItems = items.map((item) => {
    const href = `${base}${item.path}`;
    return { key: item.key, label: copy.nav[item.key], href, icon: ICONS[item.key], current: pathname === href || pathname.startsWith(`${href}/`) };
  });
  return (
    <AppShell
      skipLinkLabel={copy.skip}
      navigationLabel={copy.workspaceNav}
      openNavigationLabel={copy.openMenu}
      closeNavigationLabel={copy.closeMenu}
      collapseNavigationLabel={copy.collapseMenu}
      expandNavigationLabel={copy.expandMenu}
      brand={<span className="type-section">{copy.brand}</span>}
      navigationHeader={
        // Workspace-switcher slot (W01 adds switching). Shows only the verified workspace.
        <div className="rounded-dr-md bg-dr-subtle px-3 py-2">
          <p className="type-label [overflow-wrap:anywhere]">{workspace.name}</p>
          <p className="type-caption text-dr-muted">{copy.roles[workspace.role]}</p>
        </div>
      }
      navigation={<SideNav items={navItems} linkComponent={Link} />}
    >
      {children}
    </AppShell>
  );
}
