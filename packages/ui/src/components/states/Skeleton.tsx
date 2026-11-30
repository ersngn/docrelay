import type { HTMLAttributes } from "react";

import { cn } from "../../lib/cn";

/*
 * Skeleton — placeholder that keeps the final size (UI_Design_System.md §04: "skeleton ölçü korur").
 * Decorative: hidden from assistive tech; wrap groups in LoadingState for the busy/status semantics.
 * The pulse stops under prefers-reduced-motion. Server-renderable.
 */
const SHAPES = { text: "rounded-dr-sm", block: "rounded-dr-lg", circle: "rounded-dr-full" } as const;

export interface SkeletonProps extends HTMLAttributes<HTMLDivElement> {
  shape?: keyof typeof SHAPES;
}

export function Skeleton({ shape = "text", className, ...props }: SkeletonProps) {
  return <div data-skeleton="" aria-hidden="true" className={cn("animate-pulse bg-dr-subtle motion-reduce:animate-none", SHAPES[shape], className)} {...props} />;
}
