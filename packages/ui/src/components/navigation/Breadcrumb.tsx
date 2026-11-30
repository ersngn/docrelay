import { ChevronRight } from "lucide-react";
import type { ElementType } from "react";

import { cn } from "../../lib/cn";
import { focusRing } from "../../lib/styles";

/*
 * Breadcrumb — only the hierarchy that is needed (UI_Design_System.md §04). A labelled nav landmark
 * with an ordered list; the last item is the current page (aria-current, not a link). Separators are
 * decorative. Server-renderable; pass `linkComponent` (e.g. Next.js Link) for client navigation.
 */
export interface BreadcrumbItem {
  label: string;
  /** Omit on the current (last) item. */
  href?: string;
}

export interface BreadcrumbProps {
  /** Accessible name of the landmark (localized), e.g. "İçerik yolu" / "Breadcrumb". */
  label: string;
  items: readonly BreadcrumbItem[];
  linkComponent?: ElementType;
  className?: string;
}

export function Breadcrumb({ label, items, linkComponent: LinkComponent = "a", className }: BreadcrumbProps) {
  return (
    <nav aria-label={label} className={cn("min-w-0", className)}>
      <ol className="flex flex-wrap items-center gap-x-1 gap-y-0.5 type-body">
        {items.map((item, index) => {
          const last = index === items.length - 1;
          return (
            <li key={`${index}-${item.label}`} className="flex min-w-0 items-center gap-1">
              {last || !item.href ? (
                <span aria-current={last ? "page" : undefined} className="font-medium text-dr-text [overflow-wrap:anywhere]">
                  {item.label}
                </span>
              ) : (
                <LinkComponent
                  href={item.href}
                  className={cn("inline-flex items-center rounded-dr-sm text-dr-link underline underline-offset-2 hover:decoration-2 max-tablet:min-h-11 [overflow-wrap:anywhere]", focusRing)}
                >
                  {item.label}
                </LinkComponent>
              )}
              {!last && <ChevronRight aria-hidden="true" className="size-4 shrink-0 text-dr-muted rtl:rotate-180" />}
            </li>
          );
        })}
      </ol>
    </nav>
  );
}
