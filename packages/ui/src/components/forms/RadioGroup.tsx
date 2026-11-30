"use client";

import { RadioGroup as RadixRadioGroup } from "radix-ui";
import { useId, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing, transition } from "../../lib/styles";
import { InlineError } from "../feedback/InlineError";
import { FieldHint, useFieldDescription } from "./Field";

/*
 * RadioGroup — single choice (UI_Design_System.md §04) on Radix RadioGroup: one tab stop, arrow keys
 * move and select, disabled options are skipped. A fieldset/legend names the group for every
 * assistive technology; the error and hint describe the radiogroup.
 */
export interface RadioOption {
  value: string;
  label: ReactNode;
  description?: ReactNode;
  disabled?: boolean;
}

export interface RadioGroupProps {
  legend: ReactNode;
  options: readonly RadioOption[];
  hint?: ReactNode;
  error?: ReactNode;
  required?: boolean;
  disabled?: boolean;
  name?: string;
  value?: string;
  defaultValue?: string;
  onValueChange?: (value: string) => void;
  orientation?: "vertical" | "horizontal";
  id?: string;
  className?: string;
}

export function RadioGroup({ legend, options, hint, error, required, disabled, name, value, defaultValue, onValueChange, orientation = "vertical", id, className }: RadioGroupProps) {
  const d = useFieldDescription({ id, hint, error });
  const legendId = `${d.id}-legend`;
  const optionBase = useId();
  return (
    <fieldset className={cn("flex min-w-0 flex-col gap-2", className)}>
      <legend id={legendId} className="mb-2 type-label text-dr-text [overflow-wrap:anywhere]">
        {legend}
        {required && (
          <span aria-hidden="true" className="ms-0.5 text-dr-error">
            *
          </span>
        )}
      </legend>
      <RadixRadioGroup.Root
        id={d.id}
        name={name}
        value={value}
        defaultValue={defaultValue}
        onValueChange={onValueChange}
        required={required}
        disabled={disabled}
        orientation={orientation}
        aria-labelledby={legendId}
        aria-describedby={d.describedBy}
        aria-invalid={d.invalid || undefined}
        aria-required={required || undefined}
        className={cn("flex gap-2", orientation === "vertical" ? "flex-col" : "flex-row flex-wrap gap-x-6")}
      >
        {options.map((option) => {
          const itemId = `${optionBase}-${option.value}`;
          const descriptionId = option.description ? `${itemId}-description` : undefined;
          return (
            <div key={option.value} className="flex items-start gap-2 max-tablet:min-h-11">
              <RadixRadioGroup.Item
                id={itemId}
                value={option.value}
                disabled={option.disabled}
                aria-describedby={descriptionId}
                className={cn(
                  "peer mt-px inline-flex size-[1.125rem] shrink-0 items-center justify-center rounded-dr-full border border-dr-control bg-dr-surface max-tablet:mt-[0.8125rem]",
                  "data-[state=checked]:border-dr-primary aria-invalid:border-dr-error",
                  "disabled:cursor-not-allowed disabled:border-dr-disabled-text disabled:bg-dr-disabled-bg",
                  focusRing,
                  transition,
                )}
              >
                <RadixRadioGroup.Indicator className="size-2.5 rounded-dr-full bg-dr-primary" />
              </RadixRadioGroup.Item>
              <div className="min-w-0 flex-1">
                <label htmlFor={itemId} className={cn("block type-body [overflow-wrap:anywhere] max-tablet:flex max-tablet:min-h-11 max-tablet:items-center", option.disabled ? "cursor-not-allowed text-dr-disabled-text" : "text-dr-text")}>
                  {option.label}
                </label>
                {option.description && (
                  <p id={descriptionId} className="type-body text-dr-muted [overflow-wrap:anywhere]">
                    {option.description}
                  </p>
                )}
              </div>
            </div>
          );
        })}
      </RadixRadioGroup.Root>
      {error && <InlineError id={d.errorId}>{error}</InlineError>}
      {hint && <FieldHint id={d.hintId}>{hint}</FieldHint>}
    </fieldset>
  );
}
