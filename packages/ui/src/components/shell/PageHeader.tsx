import type { ReactNode } from "react";

import { cn } from "../../lib/cn";

/*
 * PageHeader — the page's single h1, optional breadcrumb, description and actions (UI_Design_System.md
 * §03 page type, §04 "tek ana CTA"). Actions wrap under the title on narrow screens. Server-renderable.
 */
export interface PageHeaderProps {
  title: ReactNode;
  description?: ReactNode;
  breadcrumb?: ReactNode;
  actions?: ReactNode;
  className?: string;
}

export function PageHeader({ title, description, breadcrumb, actions, className }: PageHeaderProps) {
  return (
    <div className={cn("flex flex-col gap-3 pb-6", className)}>
      {breadcrumb}
      <div className="flex flex-col gap-3 tablet:flex-row tablet:items-start tablet:justify-between">
        <div className="min-w-0">
          <h1 className="type-page text-dr-text [overflow-wrap:anywhere]">{title}</h1>
          {description && <p className="mt-1 type-body text-dr-muted [overflow-wrap:anywhere]">{description}</p>}
        </div>
        {actions && <div className="flex flex-wrap gap-2 tablet:shrink-0">{actions}</div>}
      </div>
    </div>
  );
}
