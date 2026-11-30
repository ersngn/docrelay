"use client";

import { Tabs as RadixTabs } from "radix-ui";
import type { ComponentPropsWithoutRef } from "react";

import { cn } from "../../lib/cn";
import { focusRing, transition } from "../../lib/styles";

/*
 * Tabs — UI_Design_System.md §04: active tab = underline + text; keyboard (arrows, Home/End,
 * automatic activation, Tab into the panel). On narrow screens only the tab list scrolls
 * horizontally (§04 "Mobil yatay scroll yalnız tab grubu"); the page never overflows.
 */
export const Tabs = RadixTabs.Root;

export interface TabListProps extends ComponentPropsWithoutRef<typeof RadixTabs.List> {
  /** Accessible name of the tab list (localized). */
  label: string;
}

export function TabList({ label, className, ...props }: TabListProps) {
  return (
    <RadixTabs.List
      aria-label={label}
      className={cn("flex max-w-full gap-1 overflow-x-auto border-b border-dr-border [scrollbar-width:thin]", className)}
      {...props}
    />
  );
}

export function Tab({ className, ...props }: ComponentPropsWithoutRef<typeof RadixTabs.Trigger>) {
  return (
    <RadixTabs.Trigger
      className={cn(
        "-mb-px inline-flex min-h-11 shrink-0 items-center whitespace-nowrap border-b-2 border-transparent px-3 type-label text-dr-muted",
        "hover:text-dr-text data-[state=active]:border-dr-primary data-[state=active]:font-semibold data-[state=active]:text-dr-text",
        "disabled:cursor-not-allowed disabled:text-dr-disabled-text",
        "focus-visible:-outline-offset-2",
        focusRing,
        transition,
        className,
      )}
      {...props}
    />
  );
}

export function TabPanel({ className, ...props }: ComponentPropsWithoutRef<typeof RadixTabs.Content>) {
  return <RadixTabs.Content className={cn("pt-4", focusRing, className)} {...props} />;
}
