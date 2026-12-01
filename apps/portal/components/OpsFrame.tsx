"use client";

import { OpsShell } from "@docrelay/ui/ops-shell";
import { SideNav } from "@docrelay/ui/side-nav";
import { BookOpen, Gauge, ShieldCheck, Workflow } from "lucide-react";
import Link from "next/link";
import { usePathname } from "next/navigation";
import type { ReactNode } from "react";

import type { Locale } from "../lib/i18n/locales.ts";
import type { CommonMessages } from "../lib/i18n/messages/common.ts";
import type { ShellMessages } from "../lib/i18n/messages/shell.ts";
import { LocaleSwitch } from "./LocaleSwitch.tsx";

/* Ops navigation (UX ADM-01..04). Platform metadata areas only: no tenant documents or recipient data. */
const OPS_ITEMS = [
  { key: "dashboard", path: "/ops/dashboard", icon: <Gauge /> },
  { key: "workspaces", path: "/ops/workspaces", icon: <BookOpen /> },
  { key: "jobs", path: "/ops/jobs", icon: <Workflow /> },
  { key: "security", path: "/ops/security", icon: <ShieldCheck /> },
] as const;

export function OpsFrame({
  locale,
  common,
  shell,
  children,
}: {
  locale: Locale;
  common: Pick<CommonMessages, "brand" | "skip">;
  shell: Pick<ShellMessages, "opsMarker" | "opsNav" | "openMenu" | "closeMenu" | "collapseMenu" | "expandMenu" | "opsNavItems">;
  children: ReactNode;
}) {
  const pathname = usePathname();
  const items = OPS_ITEMS.map((item) => {
    const href = `/${locale}${item.path}`;
    return { key: item.key, label: shell.opsNavItems[item.key], href, icon: item.icon, current: pathname === href || pathname.startsWith(`${href}/`) };
  });
  return (
    <OpsShell
      markerLabel={shell.opsMarker}
      skipLinkLabel={common.skip}
      navigationLabel={shell.opsNav}
      openNavigationLabel={shell.openMenu}
      closeNavigationLabel={shell.closeMenu}
      collapseNavigationLabel={shell.collapseMenu}
      expandNavigationLabel={shell.expandMenu}
      brand={<span className="type-section">{common.brand}</span>}
      headerContent={<LocaleSwitch locale={locale} />}
      navigation={<SideNav items={items} linkComponent={Link} />}
    >
      {children}
    </OpsShell>
  );
}
