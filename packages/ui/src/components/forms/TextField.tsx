import { forwardRef, type InputHTMLAttributes, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { inputBase, mobileHitArea } from "../../lib/styles";
import { Field } from "./Field";

/*
 * TextField — label, required, hint, value, error, read-only, disabled (UI_Design_System.md §04).
 * Input height 40 (md) / 48 (lg), ≥ 44 px below tablet. Text may grow; the control never clips.
 */
export interface TextFieldProps extends Omit<InputHTMLAttributes<HTMLInputElement>, "size"> {
  label: ReactNode;
  hint?: ReactNode;
  error?: ReactNode;
  size?: "md" | "lg";
}

export const TextField = forwardRef<HTMLInputElement, TextFieldProps>(function TextField(
  { label, hint, error, size = "md", required, id, className, type = "text", ...props },
  ref,
) {
  return (
    <Field label={label} hint={hint} error={error} required={required} id={id} className={className}>
      {(control) => (
        <input
          ref={ref}
          type={type}
          required={required}
          {...control}
          className={cn(inputBase, size === "lg" ? "min-h-12" : cn("min-h-10", mobileHitArea))}
          {...props}
        />
      )}
    </Field>
  );
});
