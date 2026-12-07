"use client";

import { Button } from "@docrelay/ui/button";
import { TextField, type TextFieldProps } from "@docrelay/ui/text-field";
import { Eye, EyeOff } from "lucide-react";
import { forwardRef, useId, useState } from "react";

/*
 * A password input with a visibility toggle. The toggle is a real button after the field (never inside the
 * label), states what it will do, and reports its state with aria-pressed. Showing the password changes only
 * the input type: the value is never copied anywhere.
 */
type PasswordFieldProps = Omit<TextFieldProps, "type"> & { showLabel: string; hideLabel: string };

export const PasswordField = forwardRef<HTMLInputElement, PasswordFieldProps>(function PasswordField({ showLabel, hideLabel, id, ...field }, ref) {
  const generatedId = useId();
  const inputId = id ?? generatedId;
  const [visible, setVisible] = useState(false);
  return (
    <div className="flex flex-col items-start gap-1">
      {/* Shown as text, a password must not reach a spelling or correction service, nor be changed by one. */}
      <TextField
        ref={ref}
        id={inputId}
        type={visible ? "text" : "password"}
        spellCheck={false}
        autoCorrect="off"
        autoCapitalize="none"
        className="w-full"
        {...field}
      />
      <Button
        type="button"
        intent="ghost"
        size="sm"
        className="-ms-3"
        aria-pressed={visible}
        aria-controls={inputId}
        iconStart={visible ? <EyeOff aria-hidden="true" /> : <Eye aria-hidden="true" />}
        onClick={() => setVisible((shown) => !shown)}
      >
        {visible ? hideLabel : showLabel}
      </Button>
    </div>
  );
});
