"use client";

import { Dialog as RadixDialog } from "radix-ui";

import { cn } from "../../lib/cn";
import { ModalFrame, type ModalFrameProps } from "./ModalFrame";

/*
 * Dialog — UI_Design_System.md §04: title, description, cancel and primary action; 480–640 px wide;
 * focus trap and restore; Escape closes safely. Irreversible actions compose a second confirmation
 * and a reason field inside the dialog (domain stories, not this primitive).
 */
export const Dialog = RadixDialog.Root;
export const DialogTrigger = RadixDialog.Trigger;
export const DialogClose = RadixDialog.Close;

const SIZES = { sm: "tablet:max-w-[30rem]", md: "tablet:max-w-[40rem]" } as const;

export interface DialogContentProps extends ModalFrameProps {
  /** sm = 480 px, md = 640 px (the approved range). */
  size?: keyof typeof SIZES;
}

export function DialogContent({ size = "md", ...props }: DialogContentProps) {
  return (
    <ModalFrame
      {...props}
      frameClassName={cn(
        "start-1/2 top-1/2 max-h-[calc(100dvh-2rem)] w-[calc(100%-2rem)] -translate-x-1/2 -translate-y-1/2 rounded-dr-lg rtl:translate-x-1/2",
        SIZES[size],
      )}
    />
  );
}
