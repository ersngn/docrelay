import type { LucideIcon } from "lucide-react";
import type { ReactNode } from "react";

import { cn } from "../../lib/cn";

/** Shared layout for EmptyState and ErrorState: icon, heading, description, optional action. */
export interface StatePanelProps {
  title: ReactNode;
  description?: ReactNode;
  action?: ReactNode;
  /** Heading level that fits the surrounding outline (default 2; 1 for a full-page state). */
  headingLevel?: 1 | 2 | 3 | 4;
  className?: string;
}

export function StatePanel({
  icon: Icon,
  iconClassName,
  title,
  description,
  action,
  headingLevel = 2,
  className,
  ...rest
}: StatePanelProps & { icon: LucideIcon; iconClassName: string; role?: "alert"; "data-variant": string }) {
  const Heading = `h${headingLevel}` as const;
  return (
    <section className={cn("flex flex-col items-center gap-3 rounded-dr-lg border border-dr-border bg-dr-surface px-4 py-8 text-center text-dr-text tablet:px-8", className)} {...rest}>
      <span className={cn("inline-flex size-12 items-center justify-center rounded-dr-full", iconClassName)}>
        <Icon aria-hidden="true" className="size-6" />
      </span>
      <Heading className="type-section [overflow-wrap:anywhere]">{title}</Heading>
      {description && <p className="max-w-prose type-body text-dr-muted [overflow-wrap:anywhere]">{description}</p>}
      {action && <div className="mt-1 flex flex-wrap justify-center gap-2">{action}</div>}
    </section>
  );
}
