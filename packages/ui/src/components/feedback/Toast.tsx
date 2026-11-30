"use client";

import { CircleCheck, Info, X } from "lucide-react";
import { Toast as RadixToast } from "radix-ui";
import type { ComponentPropsWithoutRef, ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing } from "../../lib/styles";
import { buttonVariants } from "../actions/Button";

/*
 * Toast — a small wrapper on the Radix Toast primitive (owner decision: shadcn's Toast is deprecated
 * and is not copied). Transient confirmations only (UI_Design_System.md §04, UX §08): success closes
 * after 5 s; timers pause on hover/focus; F8 jumps to the labelled viewport; Escape/swipe dismiss.
 * Critical or persistent errors must not be toast-only: use Banner or InlineError, so tones are
 * limited to success and info. All visible and announced strings are caller-provided (TR/EN).
 */
export const TOAST_SUCCESS_DURATION_MS = 5000;

export type ToastTone = "success" | "info";

const ICONS = { success: CircleCheck, info: Info } as const;
const ICON_TONE = { success: "text-dr-success", info: "text-dr-info" } as const;

export interface ToastProviderProps extends Omit<ComponentPropsWithoutRef<typeof RadixToast.Provider>, "label"> {
  /** Localized announcement prefix, e.g. "Bildirim" / "Notification" (Radix defaults to English). */
  label: string;
}

export function ToastProvider({ duration = TOAST_SUCCESS_DURATION_MS, ...props }: ToastProviderProps) {
  return <RadixToast.Provider duration={duration} {...props} />;
}

export function ToastViewport({ label, className }: { label: string; className?: string }) {
  return (
    <RadixToast.Viewport
      label={label}
      className={cn(
        "fixed inset-x-0 bottom-0 z-50 m-0 flex max-h-dvh list-none flex-col gap-2 p-4 tablet:start-auto tablet:end-0 tablet:w-full tablet:max-w-sm",
        focusRing,
        className,
      )}
    />
  );
}

export interface ToastProps {
  tone: ToastTone;
  title: ReactNode;
  description?: ReactNode;
  /** Optional single action; `altText` tells screen-reader users how to do it another way. */
  action?: { label: string; altText: string; onClick: () => void };
  /** Localized accessible name of the close button. */
  closeLabel: string;
  open?: boolean;
  defaultOpen?: boolean;
  onOpenChange?: (open: boolean) => void;
  /** Milliseconds; defaults to the provider's 5 s. */
  duration?: number;
}

export function Toast({ tone, title, description, action, closeLabel, open, defaultOpen, onOpenChange, duration }: ToastProps) {
  const Icon = ICONS[tone];
  return (
    <RadixToast.Root
      data-tone={tone}
      open={open}
      defaultOpen={defaultOpen}
      onOpenChange={onOpenChange}
      duration={duration}
      className="flex items-start gap-3 rounded-dr-lg border border-dr-border bg-dr-surface p-4 text-dr-text shadow-(--dr-shadow)"
    >
      <Icon aria-hidden="true" className={cn("mt-0.5 size-5 shrink-0", ICON_TONE[tone])} />
      <div className="min-w-0 flex-1">
        <RadixToast.Title className="type-label [overflow-wrap:anywhere]">{title}</RadixToast.Title>
        {description && <RadixToast.Description className="mt-0.5 type-body text-dr-muted [overflow-wrap:anywhere]">{description}</RadixToast.Description>}
        {action && (
          <RadixToast.Action altText={action.altText} asChild>
            <button type="button" onClick={action.onClick} className={cn(buttonVariants({ intent: "secondary", size: "sm" }), "mt-2")}>
              {action.label}
            </button>
          </RadixToast.Action>
        )}
      </div>
      <RadixToast.Close
        aria-label={closeLabel}
        className={cn("-m-1 inline-flex size-8 shrink-0 items-center justify-center rounded-dr-md text-dr-muted hover:bg-dr-subtle max-tablet:size-11", focusRing)}
      >
        <X aria-hidden="true" className="size-4" />
      </RadixToast.Close>
    </RadixToast.Root>
  );
}
