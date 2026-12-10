"use client";

import { Check, ChevronsUpDown } from "lucide-react";
import { useEffect, useId, useRef, useState } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { WorkspaceMessages } from "../../lib/i18n/messages/workspaces.ts";

export interface SwitcherEntry {
  id: string;
  name: string;
}

/*
 * Workspace switcher (W01, AUTH-04 "switcher ile değiştir, eski cache temizlenir"). A disclosure with the caller's directory
 * entries (read on the server for this request). Every entry is a plain link: switching is a full document load, so no
 * React state, router-cache entry or fetched data of workspace A is shown in B, and B's pages authorize again on the
 * server. Roles shown here are presentation only. Escape closes and returns focus; the list is in DOM order.
 */
export function WorkspaceSwitcher({
  locale,
  current,
  currentRoleLabel,
  entries,
  copy,
}: {
  locale: Locale;
  current: SwitcherEntry;
  currentRoleLabel: string;
  entries: readonly SwitcherEntry[];
  copy: WorkspaceMessages["switcher"];
}) {
  const [open, setOpen] = useState(false);
  const panel = useId();
  const button = useRef<HTMLButtonElement>(null);
  const container = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) return undefined;
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        setOpen(false);
        button.current?.focus();
      }
    };
    const onPointer = (event: PointerEvent) => {
      if (!container.current?.contains(event.target as Node)) setOpen(false);
    };
    // Keyboard users who Tab out of the switcher close it too.
    const onFocus = (event: FocusEvent) => {
      if (!container.current?.contains(event.target as Node)) setOpen(false);
    };
    document.addEventListener("keydown", onKey);
    document.addEventListener("pointerdown", onPointer);
    document.addEventListener("focusin", onFocus);
    return () => {
      document.removeEventListener("keydown", onKey);
      document.removeEventListener("pointerdown", onPointer);
      document.removeEventListener("focusin", onFocus);
    };
  }, [open]);

  const others = entries.filter((entry) => entry.id !== current.id);
  const linkClass =
    "flex min-h-11 items-center gap-2 rounded-dr-md px-3 py-2 text-start [overflow-wrap:anywhere] hover:bg-dr-subtle focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus";
  return (
    <div ref={container} className="relative" data-workspace-switcher>
      <button
        ref={button}
        type="button"
        aria-expanded={open}
        aria-controls={panel}
        onClick={() => setOpen((value) => !value)}
        className="flex w-full min-h-11 items-center justify-between gap-2 rounded-dr-md bg-dr-subtle px-3 py-2 text-start focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus"
      >
        <span className="flex min-w-0 flex-col">
          <span className="sr-only">{copy.current}: </span>
          <span className="type-label [overflow-wrap:anywhere]" data-current-workspace>
            {current.name}
          </span>
          <span className="type-caption text-dr-muted">{currentRoleLabel}</span>
        </span>
        <ChevronsUpDown aria-hidden="true" className="size-4 shrink-0" />
        <span className="sr-only">{copy.label}</span>
      </button>
      {/* In flow, not an overlay (C01-T02): the open panel pushes the navigation down, so no navigation link is ever
          partly covered while it is open (WCAG 2.2 target size, axe "target-size" once a second item exists). */}
      <div id={panel} hidden={!open} className="mt-1 rounded-dr-lg border border-dr-border bg-dr-surface p-1 shadow-lg">
        <ul className="flex flex-col" aria-label={copy.label}>
          <li>
            <span className={`${linkClass} font-semibold`} aria-current="true">
              <Check aria-hidden="true" className="size-4 shrink-0" />
              {current.name}
            </span>
          </li>
          {others.map((entry) => (
            <li key={entry.id}>
              <a href={`/${locale}/w/${entry.id}`} className={`${linkClass} ps-9`} data-switch-to={entry.id}>
                {entry.name}
              </a>
            </li>
          ))}
        </ul>
        <div className="mt-1 flex flex-col border-t border-dr-border pt-1">
          <a href={`/${locale}/workspaces`} className={linkClass} data-all-workspaces>
            {copy.allWorkspaces}
          </a>
          <a href={`/${locale}/onboarding`} className={linkClass} data-switcher-create>
            {copy.createWorkspace}
          </a>
        </div>
      </div>
    </div>
  );
}
