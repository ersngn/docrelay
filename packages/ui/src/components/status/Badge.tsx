import { cloneElement, isValidElement, type HTMLAttributes, type ReactElement, type ReactNode, type SVGProps } from "react";

import { cn } from "../../lib/cn";
import type { StatusTone } from "../../status/statuses";

/*
 * Badge — generic semantic tone + caller-provided text (owner decision 2026-11-30). For domain
 * statuses use StatusBadge, which is typed against the approved §06 dictionary. Server-renderable.
 */
export type BadgeTone = StatusTone;

const TONES: Record<BadgeTone, string> = {
  neutral: "bg-dr-neutral-bg text-dr-neutral",
  info: "bg-dr-info-bg text-dr-info",
  success: "bg-dr-success-bg text-dr-success",
  warning: "bg-dr-warning-bg text-dr-warning",
  error: "bg-dr-error-bg text-dr-error",
};

export interface BadgeProps extends HTMLAttributes<HTMLSpanElement> {
  tone?: BadgeTone;
  /** Decorative icon (rendered aria-hidden); the text carries the meaning. */
  icon?: ReactElement<SVGProps<SVGSVGElement>>;
  children: ReactNode;
}

export function Badge({ tone = "neutral", icon, className, children, ...props }: BadgeProps) {
  return (
    <span
      data-tone={tone}
      className={cn(
        "inline-flex max-w-full items-center gap-1 rounded-dr-full px-2 py-0.5 type-caption font-medium [overflow-wrap:anywhere]",
        "[&_svg]:size-3.5 [&_svg]:shrink-0",
        TONES[tone],
        className,
      )}
      {...props}
    >
      {isValidElement(icon) && cloneElement(icon, { "aria-hidden": true, focusable: "false" } as SVGProps<SVGSVGElement>)}
      <span>{children}</span>
    </span>
  );
}
