"use client";

import { cloneElement, isValidElement, type ElementType, type ReactElement, type SVGProps } from "react";

import { cn } from "../../lib/cn";
import { focusRing, transition } from "../../lib/styles";
import { useShellNavigation } from "./shell-context";

/*
 * SideNav — the shell's navigation list. The current page is `aria-current="page"` and visually
 * marked by tone + weight (not colour alone: weight and the info background). Every item has a
 * ≥ 44 px hit area. Inside AppShell it becomes an icon rail on tablets when collapsed (labels stay
 * as accessible names) and closes the mobile drawer on navigation. Which items appear is decided by
 * the app; hiding an item is never authorization.
 */
export interface SideNavItem {
  key: string;
  label: string;
  href: string;
  icon?: ReactElement<SVGProps<SVGSVGElement>>;
  current?: boolean;
}

export interface SideNavProps {
  items: readonly SideNavItem[];
  /** Framework link component (e.g. Next.js Link); defaults to <a>. */
  linkComponent?: ElementType;
  className?: string;
}

export function SideNav({ items, linkComponent: LinkComponent = "a", className }: SideNavProps) {
  const { collapsed, onNavigate } = useShellNavigation();
  return (
    <ul className={cn("flex flex-col gap-0.5", className)}>
      {items.map((item) => (
        <li key={item.key}>
          <LinkComponent
            href={item.href}
            aria-current={item.current ? "page" : undefined}
            onClick={onNavigate}
            className={cn(
              "flex min-h-11 items-center gap-3 rounded-dr-md px-3 py-2 type-label text-dr-muted hover:bg-dr-subtle hover:text-dr-text",
              "aria-[current=page]:bg-dr-info-bg aria-[current=page]:font-semibold aria-[current=page]:text-dr-primary",
              "[&_svg]:size-5 [&_svg]:shrink-0",
              collapsed && "tablet:max-desktop:justify-center tablet:max-desktop:px-0",
              focusRing,
              transition,
            )}
          >
            {isValidElement(item.icon) && cloneElement(item.icon, { "aria-hidden": true, focusable: "false" } as SVGProps<SVGSVGElement>)}
            <span className={cn("min-w-0 [overflow-wrap:anywhere]", collapsed && "tablet:max-desktop:sr-only")}>{item.label}</span>
          </LinkComponent>
        </li>
      ))}
    </ul>
  );
}
