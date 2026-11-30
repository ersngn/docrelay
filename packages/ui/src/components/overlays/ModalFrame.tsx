"use client";

import { X } from "lucide-react";
import { Dialog as RadixDialog } from "radix-ui";
import type { ReactNode } from "react";

import { cn } from "../../lib/cn";
import { IconButton } from "../actions/IconButton";

/*
 * Shared modal frame for Dialog and Drawer (Radix Dialog): focus moves inside on open, Tab is trapped,
 * Escape and the close button close it, focus returns to the trigger, the page behind is inert.
 * Title names and description describes the dialog. The close button is last in DOM order so first
 * focus lands on content. No entrance animation, so prefers-reduced-motion needs no special case.
 */
export interface ModalFrameProps {
  title: ReactNode;
  description?: ReactNode;
  /** Localized accessible name of the close button, e.g. "Kapat" / "Close". */
  closeLabel: string;
  footer?: ReactNode;
  children?: ReactNode;
  className?: string;
}

export function ModalFrame({ title, description, closeLabel, footer, children, className, frameClassName }: ModalFrameProps & { frameClassName: string }) {
  return (
    <RadixDialog.Portal>
      <RadixDialog.Overlay className="fixed inset-0 z-40 bg-dr-overlay" />
      <RadixDialog.Content
        className={cn("fixed z-50 flex flex-col border border-dr-border bg-dr-surface text-dr-text shadow-(--dr-shadow) focus:outline-none", frameClassName, className)}
        {...(description ? {} : { "aria-describedby": undefined })}
      >
        <header className="flex items-start gap-4 px-4 pt-4 tablet:px-6 tablet:pt-6">
          <div className="min-w-0 flex-1 pe-10">
            <RadixDialog.Title className="type-section [overflow-wrap:anywhere]">{title}</RadixDialog.Title>
            {description && <RadixDialog.Description className="mt-1 type-body text-dr-muted [overflow-wrap:anywhere]">{description}</RadixDialog.Description>}
          </div>
        </header>
        <div className="min-h-0 flex-1 overflow-y-auto px-4 py-4 tablet:px-6">{children}</div>
        {footer && <footer className="flex flex-wrap justify-end gap-2 border-t border-dr-border px-4 py-3 tablet:px-6">{footer}</footer>}
        <RadixDialog.Close asChild>
          <IconButton label={closeLabel} icon={<X />} tooltip={false} size="sm" className="absolute end-3 top-3 tablet:end-4 tablet:top-4" />
        </RadixDialog.Close>
      </RadixDialog.Content>
    </RadixDialog.Portal>
  );
}
