import { useId, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { InlineError } from "../feedback/InlineError";

/*
 * Field — label, required marker, hint and error wired to one control (UI_Design_System.md §04,
 * UX §08 "form-label ilişkisi"). The control is rendered by the caller through a render prop that
 * receives the ids and ARIA state, so any input (native or Radix) gets the same associations.
 * The error is listed first in aria-describedby so it is read before the hint.
 */
export interface FieldDescription {
  id: string;
  hintId: string;
  errorId: string;
  describedBy: string | undefined;
  invalid: boolean;
}

export function useFieldDescription({ id, hint, error }: { id?: string; hint?: ReactNode; error?: ReactNode }): FieldDescription {
  const generated = useId();
  const base = id ?? generated;
  const hintId = `${base}-hint`;
  const errorId = `${base}-error`;
  const describedBy = [error ? errorId : null, hint ? hintId : null].filter(Boolean).join(" ") || undefined;
  return { id: base, hintId, errorId, describedBy, invalid: Boolean(error) };
}

export interface FieldControlProps {
  id: string;
  "aria-describedby": string | undefined;
  "aria-invalid": true | undefined;
  "aria-required": true | undefined;
}

export interface FieldProps {
  label: ReactNode;
  hint?: ReactNode;
  error?: ReactNode;
  required?: boolean;
  id?: string;
  className?: string;
  children: (control: FieldControlProps) => ReactNode;
}

export function FieldLabel({ htmlFor, id, required, children }: { htmlFor?: string; id?: string; required?: boolean; children: ReactNode }) {
  return (
    <label htmlFor={htmlFor} id={id} className="type-label text-dr-text [overflow-wrap:anywhere]">
      {children}
      {required && (
        <span aria-hidden="true" className="ms-0.5 text-dr-error">
          *
        </span>
      )}
    </label>
  );
}

export function FieldHint({ id, children }: { id: string; children: ReactNode }) {
  return (
    <p id={id} className="type-body text-dr-muted [overflow-wrap:anywhere]">
      {children}
    </p>
  );
}

export function Field({ label, hint, error, required = false, id, className, children }: FieldProps) {
  const d = useFieldDescription({ id, hint, error });
  return (
    <div className={cn("flex min-w-0 flex-col gap-1", className)}>
      <FieldLabel htmlFor={d.id} required={required}>
        {label}
      </FieldLabel>
      {children({ id: d.id, "aria-describedby": d.describedBy, "aria-invalid": d.invalid || undefined, "aria-required": required || undefined })}
      {error && <InlineError id={d.errorId}>{error}</InlineError>}
      {hint && <FieldHint id={d.hintId}>{hint}</FieldHint>}
    </div>
  );
}
