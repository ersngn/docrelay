import { CircleAlert, WifiOff } from "lucide-react";

import { StatePanel, type StatePanelProps } from "./StatePanel";

/*
 * ErrorState — a region that could not load (error) or has no connection (offline), distinct from
 * empty states (UI_Design_System.md §04). Messages are safe, user-facing text (§07 Errors); never
 * raw server details. Set `live` when it replaces content without a page load.
 */
const VARIANTS = {
  error: { icon: CircleAlert, tone: "bg-dr-error-bg text-dr-error" },
  offline: { icon: WifiOff, tone: "bg-dr-neutral-bg text-dr-neutral" },
} as const;

export type ErrorStateVariant = keyof typeof VARIANTS;

export interface ErrorStateProps extends StatePanelProps {
  variant: ErrorStateVariant;
  live?: boolean;
}

export function ErrorState({ variant, live = false, ...props }: ErrorStateProps) {
  const v = VARIANTS[variant];
  return <StatePanel {...props} icon={v.icon} iconClassName={v.tone} data-variant={variant} role={live ? "alert" : undefined} />;
}
