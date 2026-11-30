"use client";

import { Switch as RadixSwitch } from "radix-ui";
import { useId, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing } from "../../lib/styles";

/*
 * Switch — a setting that applies immediately (UI_Design_System.md §04); role="switch",
 * Space/Enter toggle. On/off is shown by thumb position and fill, not colour alone.
 */
export interface SwitchProps {
  label: ReactNode;
  description?: ReactNode;
  checked?: boolean;
  defaultChecked?: boolean;
  onCheckedChange?: (checked: boolean) => void;
  disabled?: boolean;
  id?: string;
  name?: string;
  className?: string;
}

export function Switch({ label, description, checked, defaultChecked, onCheckedChange, disabled, id, name, className }: SwitchProps) {
  const generated = useId();
  const switchId = id ?? generated;
  const descriptionId = description ? `${switchId}-description` : undefined;
  return (
    <div className={cn("flex items-start justify-between gap-4 max-tablet:min-h-11", className)}>
      <div className="min-w-0 flex-1">
        <label htmlFor={switchId} className={cn("block type-label [overflow-wrap:anywhere] max-tablet:flex max-tablet:min-h-11 max-tablet:items-center", disabled ? "cursor-not-allowed text-dr-disabled-text" : "text-dr-text")}>
          {label}
        </label>
        {description && (
          <p id={descriptionId} className="type-body text-dr-muted [overflow-wrap:anywhere]">
            {description}
          </p>
        )}
      </div>
      <RadixSwitch.Root
        id={switchId}
        name={name}
        checked={checked}
        defaultChecked={defaultChecked}
        onCheckedChange={onCheckedChange}
        disabled={disabled}
        aria-describedby={descriptionId}
        className={cn(
          "relative inline-flex h-6 w-11 shrink-0 items-center rounded-dr-full border border-dr-control bg-dr-neutral-bg p-0.5 transition-colors duration-(--dr-motion-fast)",
          "data-[state=checked]:border-dr-primary data-[state=checked]:bg-dr-primary",
          "disabled:cursor-not-allowed disabled:border-dr-disabled-text disabled:bg-dr-disabled-bg disabled:data-[state=checked]:bg-dr-disabled-bg",
          "max-tablet:my-2.5",
          focusRing,
        )}
      >
        <RadixSwitch.Thumb
          className={cn(
            "block size-[1.125rem] rounded-dr-full bg-dr-control transition-transform duration-(--dr-motion-fast)",
            "data-[state=checked]:translate-x-5 data-[state=checked]:bg-dr-on-primary rtl:data-[state=checked]:-translate-x-5",
            "data-disabled:bg-dr-disabled-text",
          )}
        />
      </RadixSwitch.Root>
    </div>
  );
}
