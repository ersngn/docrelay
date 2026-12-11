"use client";

import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";
import { ArrowDown, ArrowUp, Plus, Trash2 } from "lucide-react";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import {
  addOption, changeType, dateInputValue, moveOption, removeOption, setField, setOptionLabel, toFieldInput, toggleMime,
  type ConfigDraft, type FieldDraft, type RequirementType,
} from "../../requirement-fields/draft";
import { codePoints, type FieldErrorCode } from "../../requirement-fields/text";
import { ALLOWED_MIME, megabytesFromBytes, mimeToExtensions } from "../../requirement-fields/values";
import { Button } from "../actions/Button";
import { IconButton } from "../actions/IconButton";
import { InlineError } from "../feedback/InlineError";
import { Checkbox } from "./Checkbox";
import type { FieldConfigEditorMessages } from "./FieldConfigEditor.messages";
import { Select } from "./Select";
import { Textarea } from "./Textarea";
import { TextField } from "./TextField";

export { FIELD_CONFIG_EDITOR_MESSAGES, type FieldConfigEditorMessages } from "./FieldConfigEditor.messages";

/*
 * FieldConfigEditor (T01-T02; T01 design §10.3, D-10). Edits one requirement field of any of the six types through the
 * FieldDraft model; the caller owns the list, positions and persistence (the full BUS-12 template builder is T02).
 * Validation is the UI copy of ADR-020 (`toFieldInput`); the server stays authoritative and its problems can be passed
 * in `serverErrors` (paths relative to the field). Identifiers are generated once and shown read-only. Texts are typed
 * and rendered with isolated direction (dir="auto", <bdi>).
 */
export interface FieldConfigEditorProps {
  value: FieldDraft;
  onChange: (next: FieldDraft) => void;
  messages: FieldConfigEditorMessages;
  /** Show the UI rule problems (for example after a save attempt). Server problems are always shown. */
  showValidation?: boolean;
  serverErrors?: readonly { path: string; code: FieldErrorCode }[];
  readOnly?: boolean;
  disabled?: boolean;
  id?: string;
  className?: string;
}

const TYPES: readonly RequirementType[] = bounds.types;

type Focus = { kind: "label" | "moveUp" | "moveDown"; index: number } | { kind: "add" } | null;

export function FieldConfigEditor({ value, onChange, messages: t, showValidation = false, serverErrors = [], readOnly = false, disabled = false, id, className }: FieldConfigEditorProps) {
  const locked = readOnly || disabled;
  const local = showValidation ? toFieldInput(value, 0) : null;
  const problems = new Map<string, FieldErrorCode>();
  if (local && !local.ok) for (const p of local.errors) if (!problems.has(p.path)) problems.set(p.path, p.code);
  for (const p of serverErrors) problems.set(p.path, p.code);
  const message = (code: FieldErrorCode) => t.errors[code] ?? t.errors.INVALID;
  /** Every problem whose path matches one of `paths` (server problems already replace local ones per path). */
  const errorsFor = (...paths: (string | RegExp)[]) =>
    [...problems].filter(([path]) => paths.some((p) => (typeof p === "string" ? p === path : p.test(path)))).map(([path, code]) => ({ path, message: message(code) }));
  /** One control's feedback: all of its problems, each distinct text once. */
  const error = (...paths: (string | RegExp)[]) => {
    const texts = [...new Set(errorsFor(...paths).map((e) => e.message))];
    return texts.length > 0 ? texts.join(" ") : undefined;
  };
  // Problems whose path has no control for this type (for example position) are listed, never silently dropped.
  const handled = handledPaths(value.config);
  const otherProblems = [...problems].filter(([path]) => !handled.some((p) => p.test(path))).map(([, code]) => message(code));
  const uid = useId();

  const [focus, setFocus] = useState<Focus>(null);
  const root = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!focus || !root.current) return;
    const selector = focus.kind === "add" ? "[data-focus='add']" : `[data-focus='${focus.kind}-${focus.index}']`;
    root.current.querySelector<HTMLElement>(selector)?.focus();
    setFocus(null);
  }, [focus]);

  const text = { dir: "auto" as const, readOnly, disabled };
  const c = value.config;

  return (
    <div ref={root} id={id} className={cn("flex min-w-0 flex-col gap-4 rounded-dr-md border border-dr-border bg-dr-surface p-4", className)}>
      <h3 className="type-label text-dr-text">{t.title}</h3>
      <TextField
        label={t.label}
        value={value.label}
        required
        hint={t.counter(codePoints(value.label), bounds.field.label.maxLength)}
        error={error("label")}
        onChange={(e) => onChange(setField(value, { label: e.target.value }))}
        {...text}
      />
      <FieldKey uid={uid} fieldKey={value.fieldKey} t={t} problem={error("fieldKey")} />
      <Select
        label={t.type}
        value={value.type}
        options={TYPES.map((type) => ({ value: type, label: t.types[type] }))}
        disabled={locked}
        onValueChange={(next) => onChange(changeType(value, next as RequirementType))}
      />
      <Textarea
        label={t.helpText}
        value={value.helpText ?? ""}
        hint={`${t.helpTextHint} ${t.counter(codePoints(value.helpText ?? ""), bounds.field.helpText.maxLength)}`}
        error={error("helpText")}
        rows={3}
        onChange={(e) => onChange(setField(value, { helpText: e.target.value }))}
        {...text}
      />
      <Checkbox
        label={t.required}
        checked={value.isRequired}
        disabled={locked}
        onCheckedChange={(checked) => onChange(setField(value, { isRequired: checked === true }))}
      />
      <TypeSettings uid={uid} value={value} config={c} onChange={onChange} t={t} error={error} errorsFor={errorsFor} locked={locked} readOnly={readOnly} disabled={disabled} setFocus={setFocus} />
      <OtherProblems problems={otherProblems} />
    </div>
  );
}

/** The problem paths the editor shows next to a control for this configuration. */
function handledPaths(c: ConfigDraft): RegExp[] {
  const base = [/^(fieldKey|label|helpText)$/];
  switch (c.type) {
    case "file":
      return [...base, /^config\.(maxFiles|maxBytes|allowedMime)$/, /^config\.allowedMime\[\d+\]$/];
    case "short_text":
    case "long_text":
      return [...base, /^config\.(minLength|maxLength)$/];
    case "number":
      return [...base, /^config\.(min|max|scale)$/];
    case "date":
      return [...base, /^config\.(min|max)$/];
    case "single_choice":
      return [...base, /^config\.options$/, ...c.options.map((_, i) => new RegExp(`^config\\.options\\[${i}\\]\\.(label|value)$`))];
    default: {
      const exhaustive: never = c;
      throw new Error(`Unknown config ${String(exhaustive)}`);
    }
  }
}

function FieldKey({ uid, fieldKey, t, problem }: { uid: string; fieldKey: string; t: FieldConfigEditorMessages; problem: string | undefined }) {
  const label = `${uid}-key-label`;
  const errorId = `${uid}-key-error`;
  return (
    <div role="group" aria-labelledby={label} aria-describedby={problem ? errorId : undefined} className="flex flex-col gap-1">
      <span id={label} className="type-label text-dr-text">{t.fieldKey}</span>
      <bdi data-testid="field-key" className="type-body font-mono text-dr-text [overflow-wrap:anywhere]">{fieldKey}</bdi>
      <span className="type-caption text-dr-muted">{t.fieldKeyHint}</span>
      {problem && <InlineError id={errorId}>{problem}</InlineError>}
    </div>
  );
}

/** Problems whose path has no control here (for example position or the field itself): never silently dropped. */
function OtherProblems({ problems }: { problems: string[] }) {
  if (problems.length === 0) return null;
  return (
    <ul data-testid="other-problems" className="flex flex-col gap-1">
      {problems.map((text, i) => (
        <li key={i}>
          <InlineError>{text}</InlineError>
        </li>
      ))}
    </ul>
  );
}

interface TypeSettingsProps {
  uid: string;
  value: FieldDraft;
  config: ConfigDraft;
  onChange: (next: FieldDraft) => void;
  t: FieldConfigEditorMessages;
  error: (...paths: (string | RegExp)[]) => string | undefined;
  errorsFor: (...paths: (string | RegExp)[]) => { path: string; message: string }[];
  locked: boolean;
  readOnly: boolean;
  disabled: boolean;
  setFocus: (focus: Focus) => void;
}

function Grid({ children }: { children: ReactNode }) {
  return <div className="grid gap-4 tablet:grid-cols-2">{children}</div>;
}

function TypeSettings({ uid, value, config: c, onChange, t, error, errorsFor, locked, readOnly, disabled, setFocus }: TypeSettingsProps) {
  const patch = (next: Partial<ConfigDraft>) => onChange({ ...value, config: { ...c, ...next } as ConfigDraft });
  const plain = { readOnly, disabled };

  switch (c.type) {
    case "file": {
      // Every list or item problem is shown; an item problem names the format it concerns.
      const mimeErrors = [...new Set(errorsFor("config.allowedMime", /^config\.allowedMime\[\d+\]$/).map(({ path, message }) => {
        const index = /\[(\d+)\]$/.exec(path);
        if (!index) return message;
        const mime = c.allowedMime[Number(index[1])];
        return `${mime ? mimeToExtensions([mime])[0] : `#${Number(index[1]) + 1}`}: ${message}`;
      }))];
      const mimeError = mimeErrors.length > 0;
      const mimeErrorId = `${uid}-mime-error`;
      return (
        <>
          <fieldset className="flex min-w-0 flex-col gap-2" aria-describedby={mimeError ? mimeErrorId : undefined}>
            <legend className="type-label text-dr-text">{t.allowedFormats}</legend>
            <div className="flex flex-wrap gap-4">
              {ALLOWED_MIME.map((mime) => (
                <Checkbox key={mime} label={mimeToExtensions([mime])[0]} checked={c.allowedMime.includes(mime)} disabled={locked} onCheckedChange={() => onChange(toggleMime(value, mime))} />
              ))}
            </div>
            {mimeError && (
              <div id={mimeErrorId} className="flex flex-col gap-1">
                {mimeErrors.map((text) => <InlineError key={text}>{text}</InlineError>)}
              </div>
            )}
          </fieldset>
          <Grid>
            <TextField label={t.maxFiles} inputMode="numeric" value={c.maxFiles} error={error("config.maxFiles")} onChange={(e) => patch({ maxFiles: e.target.value })} {...plain} />
            <TextField label={t.maxSize} inputMode="decimal" value={c.maxMegabytes} hint={t.maxSizeHint(megabytesFromBytes(bounds.config.file.maxBytes.maximum))} error={error("config.maxBytes")} onChange={(e) => patch({ maxMegabytes: e.target.value })} {...plain} />
          </Grid>
        </>
      );
    }
    case "short_text":
    case "long_text":
      return (
        <Grid>
          <TextField label={t.minLength} inputMode="numeric" value={c.minLength} error={error("config.minLength")} onChange={(e) => patch({ minLength: e.target.value })} {...plain} />
          <TextField label={t.maxLength} inputMode="numeric" value={c.maxLength} error={error("config.maxLength")} onChange={(e) => patch({ maxLength: e.target.value })} {...plain} />
        </Grid>
      );
    case "number":
      return (
        <Grid>
          <TextField label={t.min} inputMode="text" value={c.min} hint={t.numberHint} error={error("config.min")} onChange={(e) => patch({ min: e.target.value })} {...plain} />
          <TextField label={t.max} inputMode="text" value={c.max} hint={t.numberHint} error={error("config.max")} onChange={(e) => patch({ max: e.target.value })} {...plain} />
          <Select
            label={t.scale}
            value={c.scale}
            options={Array.from({ length: bounds.config.number.scale.maximum + 1 }, (_, n) => ({ value: String(n), label: String(n) }))}
            error={error("config.scale")}
            disabled={locked}
            onValueChange={(scale) => patch({ scale })}
          />
        </Grid>
      );
    case "date":
      return (
        <Grid>
          <TextField label={t.minDate} type="date" value={c.min} error={error("config.min")} onChange={(e) => patch({ min: dateInputValue(e.target) })} {...plain} />
          <TextField label={t.maxDate} type="date" value={c.max} error={error("config.max")} onChange={(e) => patch({ max: dateInputValue(e.target) })} {...plain} />
        </Grid>
      );
    case "single_choice":
      return <Options uid={uid} value={value} options={c.options} onChange={onChange} t={t} error={error} errorsFor={errorsFor} locked={locked} readOnly={readOnly} disabled={disabled} setFocus={setFocus} />;
    default: {
      const exhaustive: never = c;
      throw new Error(`Unknown config ${String(exhaustive)}`);
    }
  }
}

function Options({ uid, value, options, onChange, t, error, locked, readOnly, disabled, setFocus }: Omit<TypeSettingsProps, "config"> & { options: { value: string; label: string }[] }) {
  const last = options.length - 1;
  // The option value has no control of its own; its problem is announced on the option's label input, together with
  // any label problem (both stay visible).
  const optionError = (i: number) => {
    const labelError = error(`config.options[${i}].label`);
    const valueError = error(`config.options[${i}].value`);
    const texts = [labelError, valueError ? `${t.optionValue}: ${valueError}` : undefined].filter(Boolean);
    return texts.length > 0 ? texts.join(" ") : undefined;
  };
  const listError = error("config.options");
  const listErrorId = `${uid}-options-error`;
  return (
    <fieldset className="flex min-w-0 flex-col gap-3" aria-describedby={listError ? listErrorId : undefined}>
      <legend className="type-label text-dr-text">{t.options}</legend>
      {listError && <InlineError id={listErrorId}>{listError}</InlineError>}
      <ol className="flex flex-col gap-3">
        {options.map((option, i) => (
          <li key={`${option.value}-${i}`} className="flex flex-col gap-2 rounded-dr-md border border-dr-border p-3">
            <div className="flex flex-col gap-2 tablet:flex-row tablet:items-end">
              <TextField
                className="min-w-0 flex-1"
                label={t.optionLabel(i + 1)}
                dir="auto"
                value={option.label}
                data-focus={`label-${i}`}
                error={optionError(i)}
                onChange={(e) => onChange(setOptionLabel(value, i, e.target.value))}
                readOnly={readOnly}
                disabled={disabled}
              />
              {!locked && (
                <div className="flex gap-1 tablet:pb-0.5">
                  <IconButton label={t.moveUp(i + 1)} icon={<ArrowUp />} data-focus={`moveUp-${i}`} disabled={i === 0} onClick={() => { onChange(moveOption(value, i, -1)); setFocus({ kind: i - 1 === 0 ? "moveDown" : "moveUp", index: i - 1 }); }} />
                  <IconButton label={t.moveDown(i + 1)} icon={<ArrowDown />} data-focus={`moveDown-${i}`} disabled={i === last} onClick={() => { onChange(moveOption(value, i, 1)); setFocus({ kind: i + 1 === last ? "moveUp" : "moveDown", index: i + 1 }); }} />
                  <IconButton
                    label={t.removeOption(i + 1)}
                    icon={<Trash2 />}
                    onClick={() => {
                      onChange(removeOption(value, i));
                      setFocus(last === 0 ? { kind: "add" } : { kind: "label", index: Math.min(i, last - 1) });
                    }}
                  />
                </div>
              )}
            </div>
            <p className="type-caption text-dr-muted">
              {t.optionValue}: <bdi data-testid={`option-value-${i}`} className="font-mono">{option.value}</bdi>
            </p>
          </li>
        ))}
      </ol>
      {!locked && (
        <Button type="button" intent="secondary" iconStart={<Plus aria-hidden="true" />} data-focus="add" onClick={() => { onChange(addOption(value, "")); setFocus({ kind: "label", index: options.length }); }}>
          {t.addOption}
        </Button>
      )}
    </fieldset>
  );
}
