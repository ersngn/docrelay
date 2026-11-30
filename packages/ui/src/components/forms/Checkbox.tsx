"use client";

import { Check, Minus } from "lucide-react";
import { Checkbox as RadixCheckbox } from "radix-ui";
import type { ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing, transition } from "../../lib/styles";
import { InlineError } from "../feedback/InlineError";
import { FieldHint, useFieldDescription } from "./Field";

/*
 * Checkbox — Radix checkbox (role="checkbox", Space toggles) with `indeterminate` → aria-checked="mixed"
 * for bulk selection (UI_Design_System.md §04). The whole label row is the hit area (≥ 44 px below tablet).
 * Use Switch for settings that apply immediately; use Checkbox when a form must be saved.
 */
export type CheckedState = boolean | "indeterminate";

export interface CheckboxProps {
  label: ReactNode;
  hint?: ReactNode;
  error?: ReactNode;
  checked?: CheckedState;
  defaultChecked?: CheckedState;
  onCheckedChange?: (checked: CheckedState) => void;
  required?: boolean;
  disabled?: boolean;
  id?: string;
  name?: string;
  value?: string;
  className?: string;
}

export function Checkbox({ label, hint, error, checked, defaultChecked, onCheckedChange, required, disabled, id, name, value, className }: CheckboxProps) {
  const d = useFieldDescription({ id, hint, error });
  return (
    <div className={cn("flex min-w-0 flex-col gap-1", className)}>
      <div className="flex items-start gap-2 max-tablet:min-h-11 max-tablet:items-center">
        <RadixCheckbox.Root
          id={d.id}
          name={name}
          value={value}
          checked={checked}
          defaultChecked={defaultChecked}
          onCheckedChange={onCheckedChange}
          required={required}
          disabled={disabled}
          aria-describedby={d.describedBy}
          aria-invalid={d.invalid || undefined}
          aria-required={required || undefined}
          className={cn(
            "peer group mt-px inline-flex size-[1.125rem] shrink-0 items-center justify-center rounded-dr-sm border border-dr-control bg-dr-surface text-dr-on-primary max-tablet:mt-0",
            "data-[state=checked]:border-dr-primary data-[state=checked]:bg-dr-primary data-[state=indeterminate]:border-dr-primary data-[state=indeterminate]:bg-dr-primary",
            "aria-invalid:border-dr-error",
            "disabled:cursor-not-allowed disabled:border-dr-disabled-text disabled:bg-dr-disabled-bg disabled:text-dr-disabled-text disabled:data-[state=checked]:bg-dr-disabled-bg",
            focusRing,
            transition,
          )}
        >
          <RadixCheckbox.Indicator className="inline-flex">
            {/* Icon follows Radix's own state, so controlled and uncontrolled (defaultChecked) agree. */}
            <Minus aria-hidden="true" data-icon="minus" className="hidden size-3.5 group-data-[state=indeterminate]:block" strokeWidth={3} />
            <Check aria-hidden="true" data-icon="check" className="hidden size-3.5 group-data-[state=checked]:block" strokeWidth={3} />
          </RadixCheckbox.Indicator>
        </RadixCheckbox.Root>
        <label htmlFor={d.id} className="min-w-0 flex-1 type-body text-dr-text peer-disabled:cursor-not-allowed peer-disabled:text-dr-disabled-text [overflow-wrap:anywhere] max-tablet:flex max-tablet:min-h-11 max-tablet:items-center">
          {label}
          {required && (
            <span aria-hidden="true" className="ms-0.5 text-dr-error">
              *
            </span>
          )}
        </label>
      </div>
      {error && (
        <InlineError id={d.errorId} className="ps-[1.625rem]">
          {error}
        </InlineError>
      )}
      {hint && (
        <div className="ps-[1.625rem]">
          <FieldHint id={d.hintId}>{hint}</FieldHint>
        </div>
      )}
    </div>
  );
}
