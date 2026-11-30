import { forwardRef, type ReactNode, type TextareaHTMLAttributes } from "react";

import { cn } from "../../lib/cn";
import { inputBase } from "../../lib/styles";
import { Field } from "./Field";

/* Textarea — same states as TextField; minimum height 96 px, vertical resize only (§04). */
export interface TextareaProps extends TextareaHTMLAttributes<HTMLTextAreaElement> {
  label: ReactNode;
  hint?: ReactNode;
  error?: ReactNode;
}

export const Textarea = forwardRef<HTMLTextAreaElement, TextareaProps>(function Textarea(
  { label, hint, error, required, id, className, rows = 4, ...props },
  ref,
) {
  return (
    <Field label={label} hint={hint} error={error} required={required} id={id} className={className}>
      {(control) => <textarea ref={ref} rows={rows} required={required} {...control} className={cn(inputBase, "min-h-24 resize-y")} {...props} />}
    </Field>
  );
});
