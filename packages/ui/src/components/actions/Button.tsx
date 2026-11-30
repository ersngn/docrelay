"use client";

import { cva, type VariantProps } from "class-variance-authority";
import { Slot } from "radix-ui";
import { forwardRef, useId, type ButtonHTMLAttributes, type HTMLAttributes, type ReactElement, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing, mobileHitArea, transition } from "../../lib/styles";
import { Spinner } from "../states/Spinner";
import { ActionTooltip, describedBy, ReasonText, type UnavailableProps } from "./unavailable";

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

type ButtonStyleProps = VariantProps<typeof buttonVariants>;

/**
 * A real <button> with the full state model. `disabled` alone is native (skipped by Tab); add
 * `disabledReason` to keep it focusable (aria-disabled), block activation (mouse, Enter, Space and
 * form submission) and expose the reason as its description and a tooltip.
 */
export type ButtonElementProps = Omit<ButtonHTMLAttributes<HTMLButtonElement>, "disabled"> &
  UnavailableProps &
  ButtonStyleProps & {
    asChild?: false;
    /**
     * Keeps the label visible, shows a spinner and blocks activation while keeping focus
     * (aria-disabled instead of disabled, so keyboard users are not thrown off the control).
     */
    loading?: boolean;
    iconStart?: ReactNode;
    iconEnd?: ReactNode;
  };

/**
 * Button styling on a single child element, typically a link (`<Button asChild><Link …/></Button>`).
 * Events and attributes are forwarded to the child. Loading, disabled, icons and `type` are rejected
 * by the types: an <a> has no honest disabled or busy state, so use a real Button for those.
 */
export type ButtonSlotProps = Omit<HTMLAttributes<HTMLElement>, "children"> &
  ButtonStyleProps & {
    asChild: true;
    children: ReactElement;
    loading?: never;
    disabled?: never;
    disabledReason?: never;
    iconStart?: never;
    iconEnd?: never;
    type?: never;
  };

export type ButtonProps = ButtonElementProps | ButtonSlotProps;

export const Button = forwardRef<HTMLButtonElement, ButtonProps>(function Button(props, ref) {
  const reasonId = useId();
  if (props.asChild) {
    const { asChild, intent, size, className, children, ...slotProps } = props;
    void asChild;
    return (
      <Slot.Root ref={ref} className={cn(buttonVariants({ intent, size }), className)} {...slotProps}>
        {children}
      </Slot.Root>
    );
  }

  const {
    asChild,
    intent,
    size,
    loading = false,
    disabled,
    disabledReason,
    iconStart,
    iconEnd,
    className,
    children,
    type,
    onClick,
    "aria-describedby": ariaDescribedBy,
    ...buttonProps
  } = props;
  void asChild;
  // Opt-in focusable unavailable mode (a reason is given): aria-disabled instead of native disabled.
  const unavailable = Boolean(disabled && disabledReason);
  // Loading keeps the intent colours (it is still the same action); only disabled switches tokens.
  const classes = cn(buttonVariants({ intent, size }), disabled && disabledLook, loading && "cursor-progress", className);

  const button = (
    <button
      ref={ref}
      type={type ?? "button"}
      {...buttonProps}
      disabled={unavailable ? undefined : disabled}
      aria-disabled={unavailable || loading || undefined}
      aria-busy={loading || undefined}
      aria-describedby={describedBy(ariaDescribedBy, unavailable ? reasonId : undefined)}
      className={classes}
      onClick={(event) => {
        // preventDefault also cancels form submission, including implicit submission (Enter in a field).
        if (loading || unavailable) {
          event.preventDefault();
          return;
        }
        onClick?.(event);
      }}
    >
      {loading ? <Spinner size="sm" decorative /> : iconStart}
      <span>{children}</span>
      {!loading && iconEnd}
      {unavailable && <ReasonText id={reasonId}>{disabledReason}</ReasonText>}
    </button>
  );
  return unavailable ? <ActionTooltip content={disabledReason}>{button}</ActionTooltip> : button;
});
