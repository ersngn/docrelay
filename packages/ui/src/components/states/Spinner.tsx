import { LoaderCircle } from "lucide-react";

import { cn } from "../../lib/cn";

/*
 * Spinner — indeterminate progress. With a `label` it is a polite live status; as `decorative`
 * (e.g. inside a loading Button, whose own label stays visible) it is hidden from assistive tech.
 * Rotation stops under prefers-reduced-motion.
 */
const SIZES = { sm: "size-4", md: "size-5", lg: "size-6" } as const;

type SpinnerProps = { size?: keyof typeof SIZES; className?: string } & (
  | { label: string; decorative?: false }
  | { label?: undefined; decorative: true }
);

export function Spinner({ size = "md", label, decorative, className }: SpinnerProps) {
  const icon = <LoaderCircle aria-hidden="true" className={cn(SIZES[size], "shrink-0 animate-spin motion-reduce:animate-none")} />;
  if (decorative) return <span className={cn("inline-flex text-current", className)}>{icon}</span>;
  return (
    <span role="status" className={cn("inline-flex items-center text-dr-primary", className)}>
      {icon}
      <span className="sr-only">{label}</span>
    </span>
  );
}
