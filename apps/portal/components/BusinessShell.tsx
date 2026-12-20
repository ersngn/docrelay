"use client";

import { AppShell } from "@docrelay/ui/app-shell";
import { SideNav } from "@docrelay/ui/side-nav";
import { Activity, CreditCard, Database, Download, FileText, FolderOpen, HelpCircle, House, LayoutDashboard, ListChecks, Settings, UserRound, Users, Zap } from "lucide-react";
import Link from "next/link";
import { usePathname } from "next/navigation";
import type { ReactElement, ReactNode, SVGProps } from "react";

import type { BusinessNavItem, BusinessNavKey } from "../lib/guards/navigation.ts";
import type { WorkspaceMembership } from "../lib/guards/types.ts";
import type { Locale } from "../lib/i18n/locales.ts";
import type { CommonMessages } from "../lib/i18n/messages/common.ts";
import type { ShellMessages } from "../lib/i18n/messages/shell.ts";
import type { WorkspaceMessages } from "../lib/i18n/messages/workspaces.ts";
import { LocaleSwitch } from "./LocaleSwitch.tsx";
import { ThemeSelector } from "./ThemeSelector.tsx";
import { SignOutButton } from "./auth/SignOutButton.tsx";
import { WorkspaceSwitcher, type SwitcherEntry } from "./workspaces/WorkspaceSwitcher.tsx";

const ICONS: Record<BusinessNavKey, ReactElement<SVGProps<SVGSVGElement>>> = {
  home: <House />,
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
 * guard and the caller's directory entries for the switcher (W01); navigation items were already filtered
 * by role and implementation on the server (presentation only). Labels come from the server as props, so
 * the translation catalog is not bundled for the browser.
 */
export function BusinessShell({
  locale,
  common,
  shell,
  workspace,
  items,
  switcher,
  children,
}: {
  locale: Locale;
  common: Pick<CommonMessages, "brand" | "skip" | "theme">;
  shell: Pick<ShellMessages, "workspaceNav" | "openMenu" | "closeMenu" | "collapseMenu" | "expandMenu" | "roles" | "nav" | "signOut" | "signOutFailed" | "account">;
  workspace: WorkspaceMembership;
  items: readonly BusinessNavItem[];
  switcher: { entries: readonly SwitcherEntry[]; copy: WorkspaceMessages["switcher"] };
  children: ReactNode;
}) {
  const pathname = usePathname();
  const base = `/${locale}/w/${workspace.workspaceId}`;
  const navItems = items.map((item) => {
    const href = `${base}${item.path}`;
    // Home is the workspace root: it is current only on itself, never as the prefix of every other page (B01-T03 QA).
    const current = pathname === href || (item.path !== "" && pathname.startsWith(`${href}/`));
    return { key: item.key, label: shell.nav[item.key], href, icon: ICONS[item.key], current };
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
        // Wraps instead of squeezing: at 320 px each control keeps its own width (WCAG 1.4.10; C01-T02 accessibility review).
        <div className="flex flex-wrap items-center justify-end gap-2 [&>*]:shrink-0">
          <LocaleSwitch locale={locale} />
          <ThemeSelector labels={common.theme} />
          <a href={`/${locale}/account`} className="rounded-dr-md px-2 py-1 type-body font-semibold text-dr-link underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus" data-account-link>
            {shell.account}
          </a>
          <SignOutButton locale={locale} label={shell.signOut} failedText={shell.signOutFailed} size="sm" />
        </div>
      }
      navigationHeader={
        // W01 switcher: the verified workspace, and the caller's other workspaces as full-load links.
        <WorkspaceSwitcher
          locale={locale}
          current={{ id: workspace.workspaceId, name: workspace.name }}
          currentRoleLabel={shell.roles[workspace.role]}
          entries={switcher.entries}
          copy={switcher.copy}
        />
      }
      navigation={<SideNav items={navItems} linkComponent={Link} />}
    >
      {children}
    </AppShell>
  );
}
