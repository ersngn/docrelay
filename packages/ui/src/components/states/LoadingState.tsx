import type { ReactNode } from "react";

import { cn } from "../../lib/cn";
import { Spinner } from "./Spinner";

/*
 * LoadingState — a busy region with a polite status label (UI_Design_System.md §07 "Accessible state").
 * Without children it shows a spinner and the visible label; with skeleton children (first load,
 * §04/UX §08) the label is kept for screen readers only.
 */
export interface LoadingStateProps {
  /** Localized description of what is loading, e.g. "Koleksiyonlar yükleniyor". */
  label: string;
  children?: ReactNode;
  className?: string;
}

export function LoadingState({ label, children, className }: LoadingStateProps) {
  return (
    <div role="status" aria-busy="true" className={cn("min-w-0", className)}>
      {children ? (
        <>
          <span className="sr-only">{label}</span>
          {children}
        </>
      ) : (
        <div className="flex items-center justify-center gap-2 py-8 type-body text-dr-muted">
          <Spinner size="md" decorative className="text-dr-primary" />
          <span>{label}</span>
        </div>
      )}
    </div>
  );
}
