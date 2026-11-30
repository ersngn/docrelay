"use client";

import { OpsShell } from "@docrelay/ui/ops-shell";
import { SideNav } from "@docrelay/ui/side-nav";
import { BookOpen, Gauge, ShieldCheck, Workflow } from "lucide-react";
import Link from "next/link";
import { usePathname } from "next/navigation";
import type { ReactNode } from "react";

import type { Locale } from "../lib/i18n/locales.ts";
import { shellCopy } from "../lib/i18n/shell-copy.ts";

/* Ops navigation (UX ADM-01..04). Platform metadata areas only: no tenant documents or recipient data. */
const OPS_ITEMS = [
  { key: "dashboard", path: "/ops/dashboard", icon: <Gauge /> },
  { key: "workspaces", path: "/ops/workspaces", icon: <BookOpen /> },
  { key: "jobs", path: "/ops/jobs", icon: <Workflow /> },
  { key: "security", path: "/ops/security", icon: <ShieldCheck /> },
] as const;

export function OpsFrame({ locale, children }: { locale: Locale; children: ReactNode }) {
  const copy = shellCopy(locale);
  const pathname = usePathname();
  const items = OPS_ITEMS.map((item) => {
    const href = `/${locale}${item.path}`;
    return { key: item.key, label: copy.opsNavItems[item.key], href, icon: item.icon, current: pathname === href || pathname.startsWith(`${href}/`) };
  });
  return (
    <OpsShell
      markerLabel={copy.opsMarker}
      skipLinkLabel={copy.skip}
      navigationLabel={copy.opsNav}
      openNavigationLabel={copy.openMenu}
      closeNavigationLabel={copy.closeMenu}
      collapseNavigationLabel={copy.collapseMenu}
      expandNavigationLabel={copy.expandMenu}
      brand={<span className="type-section">{copy.brand}</span>}
      navigation={<SideNav items={items} linkComponent={Link} />}
    >
      {children}
    </OpsShell>
  );
}
