"use client";

import Link from "next/link";
import { useCallback, useEffect, useId, useRef, useState } from "react";

import { Icon } from "./Icon";

export type NavItem = { href: string; label: string; current: boolean };

/**
 * Disclosure-pattern menu for viewports below 1200px: a real <button> with aria-expanded controls an
 * inline panel (not a modal, so no focus trap). Escape closes it and returns focus to the button.
 */
export function MobileNav({
  items,
  navLabel,
  openLabel,
  closeLabel,
  cta,
  language,
}: {
  items: NavItem[];
  navLabel: string;
  openLabel: string;
  closeLabel: string;
  cta: { href: string; label: string };
  language: { href: string; name: string; label: string; lang: string; code: string };
}) {
  const [open, setOpen] = useState(false);
  const panelId = useId();
  const buttonRef = useRef<HTMLButtonElement>(null);
  const rootRef = useRef<HTMLDivElement>(null);

  const close = useCallback((restoreFocus: boolean) => {
    setOpen(false);
    if (restoreFocus) buttonRef.current?.focus();
  }, []);

  useEffect(() => {
    if (!open) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") close(true);
    };
    // WCAG 2.4.11: never leave the open panel covering content that has keyboard focus.
    const onFocusIn = (e: FocusEvent) => {
      if (!rootRef.current?.contains(e.target as Node)) close(false);
    };
    const onPointer = (e: PointerEvent) => {
      if (!rootRef.current?.contains(e.target as Node)) close(false);
    };
    document.addEventListener("keydown", onKey);
    document.addEventListener("focusin", onFocusIn);
    document.addEventListener("pointerdown", onPointer);
    return () => {
      document.removeEventListener("keydown", onKey);
      document.removeEventListener("focusin", onFocusIn);
      document.removeEventListener("pointerdown", onPointer);
    };
  }, [open, close]);

  return (
    <div ref={rootRef} className="desktop:hidden">
      <button
        ref={buttonRef}
        type="button"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={() => setOpen((v) => !v)}
        className="focus-ring inline-flex size-11 items-center justify-center rounded-dr-md text-dr-text hover:bg-dr-subtle"
      >
        <Icon name={open ? "close" : "menu"} size={22} />
        <span className="sr-only">{open ? closeLabel : openLabel}</span>
      </button>

      <div
        id={panelId}
        hidden={!open}
        className="absolute inset-x-0 top-full max-h-[calc(100dvh-var(--mk-header))] overflow-y-auto border-b border-dr-border bg-dr-surface shadow-[var(--dr-shadow)]"
      >
        <nav aria-label={navLabel} className="mx-auto max-w-[75rem] px-4 py-4 tablet:px-6">
          <ul className="flex flex-col">
            {items.map((item) => (
              <li key={item.href}>
                <Link
                  href={item.href}
                  aria-current={item.current ? "page" : undefined}
                  onClick={() => close(false)}
                  className="focus-ring flex min-h-12 items-center rounded-dr-md px-3 text-base font-medium text-dr-text hover:bg-dr-subtle aria-[current=page]:text-dr-primary aria-[current=page]:underline aria-[current=page]:underline-offset-8"
                >
                  {item.label}
                </Link>
              </li>
            ))}
          </ul>
          <div className="mt-4 flex flex-col gap-3 border-t border-dr-border pt-4">
            <a
              href={language.href}
              hrefLang={language.lang}
              lang={language.lang}
              aria-label={language.label}
              className="focus-ring flex min-h-12 items-center gap-2 rounded-dr-md px-3 font-medium text-dr-text hover:bg-dr-subtle"
            >
              <Icon name="globe" size={18} />
              {language.name}
            </a>
            <Link
              href={cta.href}
              onClick={() => close(false)}
              className="focus-ring inline-flex min-h-12 items-center justify-center rounded-dr-md bg-dr-primary px-5 font-semibold text-dr-on-primary hover:bg-dr-primary-hover"
            >
              {cta.label}
            </Link>
          </div>
        </nav>
      </div>
    </div>
  );
}
