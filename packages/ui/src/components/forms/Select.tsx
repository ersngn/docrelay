"use client";

import { Check, ChevronDown } from "lucide-react";
import { Select as RadixSelect } from "radix-ui";
import type { ReactNode } from "react";

import { cn } from "../../lib/cn";
import { inputBase, mobileHitArea } from "../../lib/styles";
import { Field } from "./Field";

/*
 * Select — single choice from a short list (UI_Design_System.md §04), on the Radix Select primitive
 * (listbox with typeahead, arrow keys, Escape, focus return). The label stays fixed; long options wrap.
 * Search, multi-select and async loading (the Combobox half of §04) are not in the approved F05-T01
 * inventory and are not implemented here.
 */
export interface SelectOption {
  value: string;
  label: string;
  disabled?: boolean;
}

export interface SelectProps {
  label: ReactNode;
  options: readonly SelectOption[];
  placeholder?: string;
  hint?: ReactNode;
  error?: ReactNode;
  required?: boolean;
  disabled?: boolean;
  id?: string;
  name?: string;
  value?: string;
  defaultValue?: string;
  onValueChange?: (value: string) => void;
  className?: string;
}

export function Select({ label, options, placeholder, hint, error, required, disabled, id, name, value, defaultValue, onValueChange, className }: SelectProps) {
  return (
    <Field label={label} hint={hint} error={error} required={required} id={id} className={className}>
      {(control) => (
        <RadixSelect.Root name={name} value={value} defaultValue={defaultValue} onValueChange={onValueChange} disabled={disabled} required={required}>
          <RadixSelect.Trigger
            {...control}
            className={cn(
              inputBase,
              "flex min-h-10 items-center justify-between gap-2 text-start data-placeholder:text-dr-muted",
              "disabled:cursor-not-allowed",
              mobileHitArea,
            )}
          >
            <span className="min-w-0 [overflow-wrap:anywhere]">
              <RadixSelect.Value placeholder={placeholder} />
            </span>
            <RadixSelect.Icon asChild>
              <ChevronDown aria-hidden="true" className="size-4 shrink-0 text-dr-muted" />
            </RadixSelect.Icon>
          </RadixSelect.Trigger>
          <RadixSelect.Portal>
            <RadixSelect.Content
              position="popper"
              sideOffset={4}
              collisionPadding={8}
              className="z-50 max-h-(--radix-select-content-available-height) w-(--radix-select-trigger-width) max-w-[calc(100vw-1rem)] overflow-hidden rounded-dr-md border border-dr-border bg-dr-surface text-dr-text shadow-(--dr-shadow)"
            >
              <RadixSelect.Viewport className="p-1">
                {options.map((option) => (
                  <RadixSelect.Item
                    key={option.value}
                    value={option.value}
                    disabled={option.disabled}
                    className={cn(
                      "relative flex min-h-10 cursor-default items-start gap-2 rounded-dr-sm py-2 ps-8 pe-2 text-base/6 tablet:type-body select-none outline-none",
                      "data-highlighted:bg-dr-subtle data-highlighted:outline-2 data-highlighted:-outline-offset-2 data-highlighted:outline-dr-focus",
                      "data-disabled:text-dr-disabled-text",
                      mobileHitArea,
                    )}
                  >
                    <RadixSelect.ItemIndicator className="absolute start-2 top-2.5 inline-flex">
                      <Check aria-hidden="true" className="size-4 text-dr-primary" />
                    </RadixSelect.ItemIndicator>
                    <RadixSelect.ItemText>{option.label}</RadixSelect.ItemText>
                  </RadixSelect.Item>
                ))}
              </RadixSelect.Viewport>
            </RadixSelect.Content>
          </RadixSelect.Portal>
        </RadixSelect.Root>
      )}
    </Field>
  );
}
