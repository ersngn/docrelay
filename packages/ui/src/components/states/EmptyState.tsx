import { FolderPlus, Lock, SearchX } from "lucide-react";

import { StatePanel, type StatePanelProps } from "./StatePanel";

/*
 * EmptyState — first use, no results and no access are visibly different (UI_Design_System.md §04,
 * UX §08). Errors and offline use ErrorState. Server-renderable.
 */
const VARIANTS = {
  "first-use": { icon: FolderPlus, tone: "bg-dr-info-bg text-dr-info" },
  "no-results": { icon: SearchX, tone: "bg-dr-neutral-bg text-dr-neutral" },
  "no-access": { icon: Lock, tone: "bg-dr-warning-bg text-dr-warning" },
} as const;

export type EmptyStateVariant = keyof typeof VARIANTS;

export interface EmptyStateProps extends StatePanelProps {
  variant: EmptyStateVariant;
}

export function EmptyState({ variant, ...props }: EmptyStateProps) {
  const v = VARIANTS[variant];
  return <StatePanel {...props} icon={v.icon} iconClassName={v.tone} data-variant={variant} />;
}
