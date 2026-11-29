import Link from "next/link";
import type { ReactNode } from "react";

import { Icon } from "./Icon";

type Variant = "primary" | "secondary" | "ghost";
type Size = "md" | "lg";

const base =
  "inline-flex max-w-full items-center justify-center gap-2 rounded-dr-md text-center font-semibold " +
  "transition-colors duration-[var(--dr-motion-fast)] focus-ring";

const variants: Record<Variant, string> = {
  primary: "bg-dr-primary text-dr-on-primary hover:bg-dr-primary-hover active:bg-dr-primary-pressed",
  secondary:
    "border border-dr-control bg-dr-surface text-dr-text hover:bg-dr-subtle active:bg-dr-neutral-bg",
  ghost: "text-dr-link underline-offset-4 hover:underline",
};

const sizes: Record<Size, string> = {
  md: "min-h-11 px-4 py-2 text-[0.9375rem]",
  lg: "min-h-12 px-5 py-2.5 text-base",
};

export function buttonClasses(variant: Variant = "primary", size: Size = "md") {
  return `${base} ${variants[variant]} ${variant === "ghost" ? "min-h-11 px-1" : sizes[size]}`;
}

export function ButtonLink({
  href,
  children,
  variant = "primary",
  size = "md",
  arrow = false,
  className = "",
}: {
  href: string;
  children: ReactNode;
  variant?: Variant;
  size?: Size;
  arrow?: boolean;
  className?: string;
}) {
  return (
    <Link href={href} className={`${buttonClasses(variant, size)} ${className}`}>
      {children}
      {arrow ? <Icon name="arrowRight" size={18} /> : null}
    </Link>
  );
}
