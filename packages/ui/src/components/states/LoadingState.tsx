import type { ReactNode } from "react";

import { cn } from "../../lib/cn";
import { Spinner } from "./Spinner";

/*
 * LoadingState — announces what is loading through one polite status region (UI_Design_System.md §07
 * "Accessible state"). The status itself is never marked busy: aria-busy tells assistive technology to
 * hold back changes, so it belongs on the region that is being filled, not on the announcement.
 *
 * - Without children: a spinner and the visible label (the status region).
 * - With skeleton children (first load, §04/UX §08): the label is screen-reader-only and the skeletons
 *   sit in a sibling region marked aria-busy="true".
 *
 * Consumer pattern for real data: put `aria-busy={loading}` on the region that receives the data and
 * render <LoadingState> NEXT TO it (never inside it), removing it when loading finishes.
 */
export interface LoadingStateProps {
  /** Localized description of what is loading, e.g. "Koleksiyonlar yükleniyor". */
  label: string;
  /** Optional placeholders (e.g. Skeleton) shown in a busy region while loading. */
  children?: ReactNode;
  className?: string;
}

export function LoadingState({ label, children, className }: LoadingStateProps) {
  if (children) {
    return (
      <div className={cn("min-w-0", className)}>
        <span role="status" className="sr-only">
          {label}
        </span>
        <div aria-busy="true">{children}</div>
      </div>
    );
  }
  return (
    <div className={cn("min-w-0", className)}>
      <div role="status" className="flex items-center justify-center gap-2 py-8 type-body text-dr-muted">
        <Spinner size="md" decorative className="text-dr-primary" />
        <span>{label}</span>
      </div>
    </div>
  );
}
