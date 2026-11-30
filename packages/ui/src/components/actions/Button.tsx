import { cva, type VariantProps } from "class-variance-authority";
import { Slot } from "radix-ui";
import { forwardRef, type ButtonHTMLAttributes, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing, mobileHitArea, transition } from "../../lib/styles";
import { Spinner } from "../states/Spinner";

/*
 * Button — UI_Design_System.md §04: Primary/Secondary/Ghost/Danger; sm/md/lg (32/40/48 px);
 * default/hover/pressed/focus/disabled/loading. Figma `Button / Primary` (2:2) and
 * `Button / Secondary` (2:4): 40 px, radius 8, Inter 14/20 semibold.
 */
export const buttonVariants = cva(
  cn(
    "inline-flex max-w-full items-center justify-center gap-2 rounded-dr-md border text-center text-sm/5 font-semibold [overflow-wrap:anywhere]",
    "[&_svg]:size-4 [&_svg]:shrink-0",
    focusRing,
    transition,
  ),
  {
    variants: {
      intent: {
        primary: "border-transparent bg-dr-primary text-dr-on-primary hover:bg-dr-primary-hover active:bg-dr-primary-pressed",
        secondary: "border-dr-border bg-dr-surface text-dr-text hover:bg-dr-subtle active:bg-dr-neutral-bg",
        ghost: "border-transparent bg-transparent text-dr-text hover:bg-dr-subtle active:bg-dr-neutral-bg",
        // No on-error token exists; surface is the contrasting text colour in both themes (PR deviation note).
        danger: "border-transparent bg-dr-error text-dr-surface hover:bg-dr-error/90 active:bg-dr-error/80",
      },
      size: {
        sm: cn("min-h-8 px-3 py-1.5", mobileHitArea),
        md: cn("min-h-10 px-4 py-2", mobileHitArea),
        lg: "min-h-12 px-5 py-3 text-base/6",
      },
    },
    defaultVariants: { intent: "primary", size: "md" },
  },
);

const disabledLook = "cursor-not-allowed border-transparent bg-dr-disabled-bg text-dr-disabled-text hover:bg-dr-disabled-bg active:bg-dr-disabled-bg";

export interface ButtonProps extends ButtonHTMLAttributes<HTMLButtonElement>, VariantProps<typeof buttonVariants> {
  /**
   * Keeps the label visible, shows a spinner and blocks activation while keeping focus
   * (aria-disabled instead of disabled, so keyboard users are not thrown off the control).
   */
  loading?: boolean;
  iconStart?: ReactNode;
  iconEnd?: ReactNode;
  /** Renders the single child (e.g. a Next.js <Link>) with button styling. */
  asChild?: boolean;
}

export const Button = forwardRef<HTMLButtonElement, ButtonProps>(function Button(
  { intent, size, loading = false, disabled, iconStart, iconEnd, asChild = false, className, children, type, onClick, ...props },
  ref,
) {
  // Loading keeps the intent colours (it is still the same action); only disabled switches tokens.
  const classes = cn(buttonVariants({ intent, size }), disabled && disabledLook, loading && "cursor-progress", className);

  if (asChild) {
    return (
      <Slot.Root ref={ref} className={classes} {...props}>
        {children}
      </Slot.Root>
    );
  }

  return (
    <button
      ref={ref}
      type={type ?? "button"}
      disabled={disabled}
      aria-disabled={loading || undefined}
      aria-busy={loading || undefined}
      className={classes}
      onClick={(event) => {
        if (loading) {
          event.preventDefault();
          return;
        }
        onClick?.(event);
      }}
      {...props}
    >
      {loading ? <Spinner size="sm" decorative /> : iconStart}
      <span>{children}</span>
      {!loading && iconEnd}
    </button>
  );
});
