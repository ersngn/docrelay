"use client";

import { Dialog as RadixDialog } from "radix-ui";

import { ModalFrame, type ModalFrameProps } from "./ModalFrame";

/*
 * Drawer — a modal side sheet with the same focus, Escape and restore behaviour as Dialog
 * (UI_Design_System.md §04). `start`/`end` follow the writing direction; `bottom` is a mobile sheet.
 * Built on the Radix Dialog primitive; no additional dependency.
 */
export const Drawer = RadixDialog.Root;
export const DrawerTrigger = RadixDialog.Trigger;
export const DrawerClose = RadixDialog.Close;

const SIDES = {
  end: "inset-y-0 end-0 h-full w-full max-w-md border-y-0 border-e-0",
  start: "inset-y-0 start-0 h-full w-full max-w-md border-y-0 border-s-0",
  bottom: "inset-x-0 bottom-0 max-h-[85dvh] w-full rounded-t-dr-xl border-x-0 border-b-0",
} as const;

export interface DrawerContentProps extends ModalFrameProps {
  side?: keyof typeof SIDES;
}

export function DrawerContent({ side = "end", ...props }: DrawerContentProps) {
  return <ModalFrame {...props} frameClassName={SIDES[side]} />;
}
