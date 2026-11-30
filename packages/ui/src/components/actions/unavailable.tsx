"use client";

import { Tooltip } from "radix-ui";
import type { ReactElement, ReactNode } from "react";

/*
 * Shared, internal support for an unavailable action that explains itself (UI_Design_System.md §04:
 * "Disabled aksiyonun açıklaması ulaşılabilir"). Opt-in via `disabledReason` on Button/IconButton:
 * the control stays focusable (aria-disabled, never native disabled), blocks activation, and is
 * described by the reason. Two renderings of the same text:
 *  - ReasonText: inside the control, aria-hidden so it never joins the accessible name, but referenced
 *    by aria-describedby (references resolve hidden content), so assistive tech reads it as the
 *    description. Always in the DOM, so the association never depends on the tooltip being open.
 *  - ActionTooltip: the visible explanation for sighted pointer and keyboard users (hover/focus).
 */

/** Disabled-state props: a reason is only allowed for an unavailable (disabled) action. */
export type UnavailableProps =
  | { disabled?: boolean; disabledReason?: undefined }
  | {
      disabled: true;
      /** Localized explanation of why the action is unavailable; keeps the control focusable. */
      disabledReason: string;
    };

export function ReasonText({ id, children }: { id: string; children: ReactNode }) {
  return (
    <span id={id} aria-hidden="true" className="sr-only">
      {children}
    </span>
  );
}

export function ActionTooltip({ content, children }: { content: ReactNode; children: ReactElement }) {
  return (
    <Tooltip.Provider delayDuration={400}>
      <Tooltip.Root>
        <Tooltip.Trigger asChild>{children}</Tooltip.Trigger>
        <Tooltip.Portal>
          <Tooltip.Content sideOffset={6} className="z-50 max-w-64 rounded-dr-sm bg-dr-text px-2 py-1 type-caption text-dr-surface shadow-(--dr-shadow)">
            {content}
          </Tooltip.Content>
        </Tooltip.Portal>
      </Tooltip.Root>
    </Tooltip.Provider>
  );
}

/** Joins describedby ids, ignoring empty values. */
export function describedBy(...ids: (string | undefined)[]): string | undefined {
  const joined = ids.filter(Boolean).join(" ");
  return joined || undefined;
}
