"use client";

import { Menu, PanelLeftClose, PanelLeftOpen } from "lucide-react";
import { useEffect, useId, useState, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { IconButton } from "../actions/IconButton";
import { SkipLink } from "../navigation/SkipLink";
import { Drawer, DrawerContent, DrawerTrigger } from "../overlays/Drawer";
import { ShellNavigationContext } from "./shell-context";

/*
 * AppShell — the authenticated application frame (UI_Design_System.md §03/§07, UX §08 App shell):
 * skip link first; a 64 px banner; navigation as a drawer below 768 px, a collapsible sidebar from
 * 768 px and a fixed 240 px sidebar from 1200 px (structural widths in px so 200 % text does not
 * double them; labels wrap instead); main content with 16/24/32 px gutters. Exactly one
 * navigation landmark is exposed at a time (the sidebar is display:none on mobile; the drawer's nav
 * exists only while open). All strings are props (TR/EN from the app). The shell renders whatever
 * the app passes: it never decides access — route guards do, on the server.
 */
export interface AppShellProps {
  skipLinkLabel: string;
  /** Accessible name of the navigation landmark and of the mobile drawer. */
  navigationLabel: string;
  openNavigationLabel: string;
  closeNavigationLabel: string;
  collapseNavigationLabel: string;
  expandNavigationLabel: string;
  brand: ReactNode;
  /** Optional context marker next to the brand (OpsShell uses it). */
  marker?: ReactNode;
  /** Usually a <SideNav>. */
  navigation: ReactNode;
  /** Above the navigation, e.g. the workspace-switcher slot. */
  navigationHeader?: ReactNode;
  /** End of the banner, e.g. language and account slots. */
  headerContent?: ReactNode;
  /** Surface variant; `ops` gets a distinct banner. */
  variant?: "business" | "ops";
  children: ReactNode;
}

/** Tailwind `tablet` breakpoint (48rem); the drawer closes when the viewport reaches it. */
const TABLET_QUERY = "(min-width: 48rem)";

export function AppShell({
  skipLinkLabel,
  navigationLabel,
  openNavigationLabel,
  closeNavigationLabel,
  collapseNavigationLabel,
  expandNavigationLabel,
  brand,
  marker,
  navigation,
  navigationHeader,
  headerContent,
  variant = "business",
  children,
}: AppShellProps) {
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [collapsed, setCollapsed] = useState(false);
  const sidebarId = useId();

  useEffect(() => {
    const query = window.matchMedia(TABLET_QUERY);
    const close = () => query.matches && setDrawerOpen(false);
    query.addEventListener("change", close);
    return () => query.removeEventListener("change", close);
  }, []);

  return (
    <Drawer open={drawerOpen} onOpenChange={setDrawerOpen}>
      <div className="flex min-h-dvh flex-col bg-dr-canvas text-dr-text">
        <SkipLink href="#main-content">{skipLinkLabel}</SkipLink>
        <header
          data-shell={variant}
          className={cn(
            // Sticky from tablet width only: on narrow screens the header can wrap to several lines (a third of a 320×256
            // viewport, 400 % zoom) and would sit on top of focused controls while scrolling (WCAG 2.4.11; C01-T03 CT9).
            "z-30 flex min-h-16 items-center gap-3 bg-dr-surface px-4 tablet:sticky tablet:top-0 tablet:px-6",
            variant === "ops" ? "border-b-2 border-dr-warning" : "border-b border-dr-border",
          )}
        >
          <div className="tablet:hidden">
            {/* A real Radix trigger: it owns aria-expanded/aria-controls and receives focus back on close. */}
            <DrawerTrigger asChild>
              <IconButton label={openNavigationLabel} icon={<Menu />} tooltip={false} aria-haspopup="dialog" />
            </DrawerTrigger>
          </div>
          <div className="flex min-w-0 flex-wrap items-center gap-2">
            {brand}
            {marker}
          </div>
          {headerContent && <div className="ms-auto flex min-w-0 flex-wrap items-center justify-end gap-2">{headerContent}</div>}
        </header>

        <div className="flex min-h-0 flex-1">
          <aside
            id={sidebarId}
            data-collapsed={collapsed}
            className={cn(
              "hidden shrink-0 flex-col gap-2 border-e border-dr-border bg-dr-surface tablet:flex desktop:w-[240px]",
              collapsed ? "tablet:w-[72px]" : "tablet:w-[240px]",
            )}
          >
            <div className="flex justify-end px-2 pt-2 desktop:hidden">
              <IconButton
                label={collapsed ? expandNavigationLabel : collapseNavigationLabel}
                icon={collapsed ? <PanelLeftOpen className="rtl:-scale-x-100" /> : <PanelLeftClose className="rtl:-scale-x-100" />}
                tooltip={false}
                aria-expanded={!collapsed}
                aria-controls={sidebarId}
                onClick={() => setCollapsed((value) => !value)}
              />
            </div>
            {navigationHeader && <div className={cn("px-3 pt-1 desktop:pt-4", collapsed && "tablet:max-desktop:hidden")}>{navigationHeader}</div>}
            <nav aria-label={navigationLabel} className="min-h-0 flex-1 overflow-y-auto p-2">
              <ShellNavigationContext.Provider value={{ collapsed }}>{navigation}</ShellNavigationContext.Provider>
            </nav>
          </aside>

          <main id="main-content" tabIndex={-1} className="min-w-0 flex-1 px-4 py-6 focus:outline-none tablet:px-6 desktop:px-8">
            {children}
          </main>
        </div>
      </div>

      <DrawerContent side="start" title={navigationLabel} closeLabel={closeNavigationLabel}>
        {navigationHeader && <div className="pb-3">{navigationHeader}</div>}
        <nav aria-label={navigationLabel}>
          <ShellNavigationContext.Provider value={{ collapsed: false, onNavigate: () => setDrawerOpen(false) }}>{navigation}</ShellNavigationContext.Provider>
        </nav>
      </DrawerContent>
    </Drawer>
  );
}
