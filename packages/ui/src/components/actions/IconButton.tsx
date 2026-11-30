"use client";

import { cva, type VariantProps } from "class-variance-authority";
import { cloneElement, forwardRef, isValidElement, useId, type ButtonHTMLAttributes, type ReactElement, type SVGProps } from "react";

import { cn } from "../../lib/cn";
import { focusRing, transition } from "../../lib/styles";
import { ActionTooltip, describedBy, ReasonText, type UnavailableProps } from "./unavailable";

/*
 * IconButton — UI_Design_System.md §04: 32/40/48 px, 44 px mobile hit area, tooltip + accessible
 * name, aria-pressed for toggles. The icon is decorative; `label` is the name and tooltip text.
 */
const iconButtonVariants = cva(
  cn("inline-flex shrink-0 items-center justify-center rounded-dr-md border max-tablet:min-h-11 max-tablet:min-w-11", focusRing, transition),
  {
    variants: {
      intent: {
        primary: "border-transparent bg-dr-primary text-dr-on-primary hover:bg-dr-primary-hover active:bg-dr-primary-pressed",
        secondary: "border-dr-border bg-dr-surface text-dr-text hover:bg-dr-subtle active:bg-dr-neutral-bg",
        ghost: "border-transparent bg-transparent text-dr-text hover:bg-dr-subtle active:bg-dr-neutral-bg",
        danger: "border-transparent bg-dr-error text-dr-surface hover:bg-dr-error/90 active:bg-dr-error/80",
      },
      size: {
        sm: "size-8 [&_svg]:size-4",
        md: "size-10 [&_svg]:size-5",
        lg: "size-12 [&_svg]:size-6",
      },
    },
    defaultVariants: { intent: "ghost", size: "md" },
  },
);

export type IconButtonProps = Omit<ButtonHTMLAttributes<HTMLButtonElement>, "children" | "aria-label" | "aria-pressed" | "disabled"> &
  VariantProps<typeof iconButtonVariants> &
  UnavailableProps & {
    /** Accessible name (the action); also shown as the tooltip. */
    label: string;
    /** A Lucide (or other SVG) icon element; rendered aria-hidden. */
    icon: ReactElement<SVGProps<SVGSVGElement>>;
    /** Toggle state; omit for a plain action. */
    pressed?: boolean;
    /** Set false only where the label is already visible next to the button (ignored when a disabledReason is shown). */
    tooltip?: boolean;
  };

export const IconButton = forwardRef<HTMLButtonElement, IconButtonProps>(function IconButton(
  { label, icon, pressed, tooltip = true, intent, size, className, type, disabled, disabledReason, onClick, "aria-describedby": ariaDescribedBy, ...props },
  ref,
) {
  const reasonId = useId();
  // Opt-in focusable unavailable mode: the name stays the action, the reason is the description.
  const unavailable = Boolean(disabled && disabledReason);
  const button = (
    <button
      ref={ref}
      type={type ?? "button"}
      {...props}
      aria-label={label}
      aria-pressed={pressed}
      disabled={unavailable ? undefined : disabled}
      aria-disabled={unavailable || undefined}
      aria-describedby={describedBy(ariaDescribedBy, unavailable ? reasonId : undefined)}
      className={cn(
        iconButtonVariants({ intent, size }),
        pressed && "border-dr-primary bg-dr-info-bg text-dr-primary hover:bg-dr-info-bg",
        disabled && "cursor-not-allowed border-transparent bg-dr-disabled-bg text-dr-disabled-text hover:bg-dr-disabled-bg",
        className,
      )}
      onClick={(event) => {
        if (unavailable) {
          event.preventDefault();
          return;
        }
        onClick?.(event);
      }}
    >
      {isValidElement(icon) ? cloneElement(icon, { "aria-hidden": true, focusable: "false" } as SVGProps<SVGSVGElement>) : icon}
      {unavailable && <ReasonText id={reasonId}>{disabledReason}</ReasonText>}
    </button>
  );

  if (unavailable) {
    return (
      <ActionTooltip
        content={
          <>
            <span className="block font-medium">{label}</span>
            <span className="block">{disabledReason}</span>
          </>
        }
      >
        {button}
      </ActionTooltip>
    );
  }
  if (!tooltip || disabled) return button;
  return <ActionTooltip content={label}>{button}</ActionTooltip>;
});
