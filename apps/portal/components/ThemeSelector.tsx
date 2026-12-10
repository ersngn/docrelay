"use client";

import { Monitor, Moon, Sun } from "lucide-react";
import { useEffect, useSyncExternalStore, type ReactElement } from "react";

import { useHydrated } from "./auth/useHydrated.ts";
import { chooseTheme, followSystemTheme, themeStore, type ThemePreference } from "../lib/theme.ts";
import type { CommonMessages } from "../lib/i18n/messages/common.ts";

const ICONS: Record<ThemePreference, ReactElement> = { light: <Sun aria-hidden="true" />, dark: <Moon aria-hidden="true" />, system: <Monitor aria-hidden="true" /> };
/*
 * Light / Dark / System (W01 D-14). A native radio group (arrow keys, one tab stop, visible focus) with localized names;
 * icons are decorative. Disabled until hydration, because only the script can change the theme. System follows the
 * operating system live; an explicit choice is never overwritten by it. Needs no authentication or workspace.
 */
export function ThemeSelector({ labels }: { labels: CommonMessages["theme"] }) {
  const hydrated = useHydrated();
  const preference = useSyncExternalStore(themeStore.subscribe, themeStore.read, themeStore.readOnServer);

  // System follows the operating system live; an explicit choice is never overwritten.
  useEffect(() => followSystemTheme(), []);

  return (
    <fieldset className="flex items-center rounded-dr-md border border-dr-border p-0.5" data-theme-selector>
      <legend className="sr-only">{labels.label}</legend>
      {(["light", "dark", "system"] as const).map((option) => (
        <label
          key={option}
          className="relative inline-flex min-h-11 min-w-11 cursor-pointer items-center justify-center rounded-dr-sm text-dr-muted has-checked:bg-dr-subtle has-checked:text-dr-text has-focus-visible:outline-2 has-focus-visible:outline-offset-2 has-focus-visible:outline-dr-focus has-disabled:cursor-default [&_svg]:size-4"
          title={labels[option]}
        >
          <input
            type="radio"
            name="dr-theme"
            value={option}
            checked={preference === option}
            disabled={!hydrated}
            onChange={() => chooseTheme(option)}
            className="peer sr-only"
            data-theme-option={option}
          />
          {ICONS[option]}
          <span className="sr-only">{labels[option]}</span>
        </label>
      ))}
    </fieldset>
  );
}
