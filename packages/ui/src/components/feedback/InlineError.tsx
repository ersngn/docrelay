import { CircleAlert } from "lucide-react";
import type { HTMLAttributes, ReactNode } from "react";

import { cn } from "../../lib/cn";

/*
 * InlineError — error text + icon in the error token (never colour alone). Field errors are announced
 * through the control's aria-describedby; set `live` only when the message appears without a focus
 * change (e.g. after submit) so it is announced once as an alert.
 */
export interface InlineErrorProps extends HTMLAttributes<HTMLParagraphElement> {
  live?: boolean;
  children: ReactNode;
}

export function InlineError({ live = false, className, children, ...props }: InlineErrorProps) {
  return (
    <p data-inline-error="" role={live ? "alert" : undefined} className={cn("flex items-start gap-1.5 type-body text-dr-error", className)} {...props}>
      <CircleAlert aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
      <span className="min-w-0 [overflow-wrap:anywhere]">{children}</span>
    </p>
  );
}
