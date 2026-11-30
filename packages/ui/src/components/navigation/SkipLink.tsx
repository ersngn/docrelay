"use client";

import type { AnchorHTMLAttributes, MouseEvent } from "react";

import { cn } from "../../lib/cn";

/*
 * SkipLink — the first tab stop of every shell (UI_Design_System.md §07 Keyboard). Visually hidden
 * until focused, then shown above the page. Activation moves focus to the target directly (no hash
 * navigation or history entry; consistent across browsers); the target is made programmatically
 * focusable if needed. `data-force-visible` shows the focused appearance for visual review only.
 * (Class names are literal so Tailwind can generate them.)
 */
const SHOWN_ON_FOCUS =
  "focus:not-sr-only focus:fixed focus:start-4 focus:top-4 focus:z-50 focus:inline-flex focus:min-h-11 focus:items-center focus:rounded-dr-md focus:bg-dr-primary focus:px-4 focus:py-2 focus:type-label focus:text-dr-on-primary focus:shadow-(--dr-shadow) focus:outline-2 focus:outline-offset-2 focus:outline-dr-focus";
const SHOWN_FORCED =
  "data-force-visible:not-sr-only data-force-visible:fixed data-force-visible:start-4 data-force-visible:top-4 data-force-visible:z-50 data-force-visible:inline-flex data-force-visible:min-h-11 data-force-visible:items-center data-force-visible:rounded-dr-md data-force-visible:bg-dr-primary data-force-visible:px-4 data-force-visible:py-2 data-force-visible:type-label data-force-visible:text-dr-on-primary data-force-visible:shadow-(--dr-shadow) data-force-visible:outline-2 data-force-visible:outline-offset-2 data-force-visible:outline-dr-focus";

export type SkipLinkProps = AnchorHTMLAttributes<HTMLAnchorElement> & { href: `#${string}` };

export function SkipLink({ className, onClick, href, ...props }: SkipLinkProps) {
  const handleClick = (event: MouseEvent<HTMLAnchorElement>) => {
    onClick?.(event);
    if (event.defaultPrevented) return;
    const fragment = href.slice(1);
    let id = fragment;
    try {
      id = decodeURIComponent(fragment);
    } catch {
      // A literal "%" is not a valid escape; use the raw fragment.
    }
    const target = document.getElementById(id) ?? document.getElementById(fragment);
    if (!target) return;
    event.preventDefault();
    if (!target.hasAttribute("tabindex")) target.setAttribute("tabindex", "-1");
    target.focus();
    target.scrollIntoView({ block: "start" });
  };
  return <a href={href} onClick={handleClick} className={cn("sr-only", SHOWN_ON_FOCUS, SHOWN_FORCED, className)} {...props} />;
}
