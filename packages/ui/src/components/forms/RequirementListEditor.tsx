"use client";

import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";
import { AlertCircle, ArrowDown, ArrowUp, Copy, Plus, Trash2 } from "lucide-react";
import { useEffect, useId, useRef, useState, type FormEvent, type ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing } from "../../lib/styles";
import { toFieldInput, type FieldDraft, type RequirementType } from "../../requirement-fields/draft";
import { addField, duplicateField, MAX_FIELDS, moveField, removeField } from "../../requirement-fields/list";
import type { FieldErrorCode } from "../../requirement-fields/text";
import { Button } from "../actions/Button";
import { IconButton } from "../actions/IconButton";
import { Dialog, DialogClose, DialogContent } from "../overlays/Dialog";
import { Drawer, DrawerContent } from "../overlays/Drawer";
import { FieldConfigEditor, type FieldConfigEditorMessages } from "./FieldConfigEditor";
import type { RequirementListEditorMessages } from "./RequirementListEditor.messages";
import { Select } from "./Select";
import { TextField } from "./TextField";

export { REQUIREMENT_LIST_EDITOR_MESSAGES, type RequirementListEditorMessages } from "./RequirementListEditor.messages";

/*
 * RequirementListEditor (T02-T02; T02 design §13, owner decisions D2 and D3). Edits an ordered list of requirement fields:
 * cards in position order (no fulfilment badge, D2), add, duplicate (new key), remove with confirmation, and accessible
 * reordering (D3): "Move up", "Move down" and a position select on every card, operable by keyboard and touch (44 px
 * targets below tablet width), focus kept on the moved card's control and a polite live region announcing the result.
 * Drag and drop is not offered. The selected card is edited with the shared FieldConfigEditor: beside the list from
 * desktop width, below it on tablets, and in a full-screen panel below 768 px. The caller owns persistence; `details`
 * (for example name and description inputs) is rendered above the list. Positions are the list index (lib list.ts).
 */
export interface RequirementListEditorProps {
  fields: readonly FieldDraft[];
  onChange: (next: FieldDraft[]) => void;
  messages: RequirementListEditorMessages;
  editorMessages: FieldConfigEditorMessages;
  /**
   * Problems per card, keyed by its fieldKey (stable across moves), paths relative to the field — for example the
   * server's `fields[i].…` mapped to the key that was at index i when the request was sent. The caller drops a card's
   * entries when that card changes, so a message never outlives the input it was about.
   */
  problems?: ReadonlyMap<string, readonly { path: string; code: FieldErrorCode }[]>;
  /** Show the UI rule problems of every field (for example after a save attempt). */
  showValidation?: boolean;
  disabled?: boolean;
  details?: ReactNode;
  detailsTitle?: ReactNode;
  className?: string;
}

type Focus = { key: string; control: "select" | "up" | "down" | "position" } | { control: "add" } | null;

const TABLET = "(min-width: 48rem)";

export function RequirementListEditor({ fields, onChange, messages: t, editorMessages, problems, showValidation = false, disabled = false, details, detailsTitle, className }: RequirementListEditorProps) {
  const uid = useId();
  const [selectedKey, setSelectedKey] = useState<string | null>(fields[0]?.fieldKey ?? null);
  const [announcement, setAnnouncement] = useState("");
  // The control to focus after the list re-renders (kept in a ref; the tick only schedules the effect).
  const pendingFocus = useRef<Focus>(null);
  const [focusTick, setFocusTick] = useState(0);
  const setFocus = (target: Focus) => {
    pendingFocus.current = target;
    setFocusTick((n) => n + 1);
  };
  const [removing, setRemoving] = useState<number | null>(null);
  const [panelOpen, setPanelOpen] = useState(false);
  const [adding, setAdding] = useState(false);
  const root = useRef<HTMLDivElement>(null);

  // The selected card; when it is gone (removed, or the list was replaced by a reload) the first card is shown.
  const found = fields.findIndex((f) => f.fieldKey === selectedKey);
  const selected = found >= 0 ? found : fields.length > 0 ? 0 : -1;
  const count = fields.length;
  const name = (field: FieldDraft) => (field.label.trim() === "" ? t.untitled : field.label);

  useEffect(() => {
    const focus = pendingFocus.current;
    if (focus === null) return;
    pendingFocus.current = null;
    const card = focus.control === "add" ? "" : `[data-requirement="${CSS.escape(focus.key)}"]`;
    const selector = focus.control === "add" ? "[data-requirement-add]" : focus.control === "position" ? `${card} [data-control-wrapper="position"] [role="combobox"]` : `${card} [data-control="${focus.control}"]`;
    root.current?.querySelector<HTMLElement>(selector)?.focus();
  }, [focusTick]);

  function announce(text: string) {
    // The same text twice in a row is still announced: clear first, then set on the next frame.
    setAnnouncement("");
    requestAnimationFrame(() => setAnnouncement(text));
  }

  function move(index: number, to: number, control: "up" | "down" | "position") {
    const target = Math.max(0, Math.min(count - 1, to));
    if (target === index) return;
    const key = fields[index]!.fieldKey;
    onChange(moveField(fields, index, target));
    // The pressed button may be disabled at the new end (first or last): focus its opposite instead.
    const next = control === "up" && target === 0 ? "down" : control === "down" && target === count - 1 ? "up" : control;
    setFocus({ key, control: count === 1 ? "select" : next });
    announce(t.announceMoved(target + 1, count));
  }

  function select(index: number) {
    setSelectedKey(fields[index]!.fieldKey);
    if (typeof window !== "undefined" && !window.matchMedia(TABLET).matches) setPanelOpen(true);
  }

  function duplicate(index: number) {
    const next = duplicateField(fields, index);
    if (next === null) return;
    onChange(next);
    const key = next[index + 1]!.fieldKey;
    setSelectedKey(key);
    setFocus({ key, control: "select" });
    announce(t.announceDuplicated(name(fields[index]!)));
  }

  function confirmRemove() {
    if (removing === null) return;
    const index = removing;
    const removed = fields[index]!;
    const next = removeField(fields, index);
    setRemoving(null);
    onChange(next);
    const neighbour = next[Math.min(index, next.length - 1)];
    if (removed.fieldKey === selectedKey) setSelectedKey(neighbour?.fieldKey ?? null);
    setFocus(neighbour ? { key: neighbour.fieldKey, control: "select" } : { control: "add" });
    announce(t.announceRemoved(name(removed)));
  }

  function add(type: RequirementType, label: string) {
    const next = addField(fields, type, label);
    if (next.length === count) return;
    onChange(next);
    const key = next[count]!.fieldKey;
    setSelectedKey(key);
    setAdding(false);
    setFocus({ key, control: "select" });
    announce(t.announceAdded(label.trim() === "" ? t.untitled : label));
  }

  const editor = (field: FieldDraft, index: number, id?: string) => (
    <FieldConfigEditor
      key={field.fieldKey}
      id={id}
      value={field}
      onChange={(next) => onChange(fields.map((f, i) => (i === index ? next : f)))}
      messages={editorMessages}
      showValidation={showValidation}
      serverErrors={problems?.get(field.fieldKey) ?? []}
      disabled={disabled}
    />
  );
  const current = selected >= 0 ? fields[selected]! : null;

  return (
    <div ref={root} className={cn("grid items-start gap-6 desktop:grid-cols-[minmax(0,1fr)_minmax(0,26rem)]", className)} data-requirement-list-editor>
      <section aria-labelledby={`${uid}-details`} className="flex min-w-0 flex-col gap-4 rounded-dr-lg border border-dr-border bg-dr-surface p-4 tablet:p-6">
        <h2 id={`${uid}-details`} className="type-section">
          {detailsTitle ?? t.title}
        </h2>
        {details}
        {details && <h3 className="type-label text-dr-muted">{t.title}</h3>}
        {count === 0 ? (
          <p className="text-dr-muted" data-requirement-empty>
            {t.empty}
          </p>
        ) : (
          <ol className="flex flex-col gap-3" aria-label={t.title}>
            {fields.map((field, index) => {
              const label = name(field);
              // Server problems for this card, or (after a save attempt) its own rule problems, computed live.
              const hasProblems = (problems?.get(field.fieldKey)?.length ?? 0) > 0 || (showValidation && !toFieldInput(field, index).ok);
              const isSelected = index === selected;
              return (
                <li
                  key={field.fieldKey}
                  data-requirement={field.fieldKey}
                  className={cn("flex flex-col gap-3 rounded-dr-lg border bg-dr-surface p-3 tablet:p-4", isSelected ? "border-dr-primary" : "border-dr-border", hasProblems && "border-dr-error")}
                >
                  <div className="flex min-w-0 flex-col items-start gap-1">
                    <button
                      type="button"
                      data-control="select"
                      aria-current={isSelected ? "true" : undefined}
                      onClick={() => select(index)}
                      className={cn("min-h-11 w-full min-w-0 rounded-dr-md text-start font-semibold [overflow-wrap:anywhere]", focusRing)}
                    >
                      <span className="sr-only">{t.editSettings}: </span>
                      <bdi>{label}</bdi>
                    </button>
                    <span className="type-caption text-dr-muted">
                      {editorMessages.types[field.type]} · {field.isRequired ? t.required : t.optional}
                    </span>
                    {hasProblems && (
                      <span className="inline-flex items-center gap-1 type-caption text-dr-error">
                        <AlertCircle aria-hidden="true" className="size-4" />
                        {t.hasProblems}
                      </span>
                    )}
                  </div>
                  <div role="group" aria-label={t.controls(label)} className="flex flex-wrap items-end justify-between gap-2">
                    <div className="flex items-end gap-2">
                      <IconButton label={t.moveUp(label)} icon={<ArrowUp />} tooltip={false} data-control="up" disabled={disabled || index === 0} onClick={() => move(index, index - 1, "up")} />
                      <IconButton label={t.moveDown(label)} icon={<ArrowDown />} tooltip={false} data-control="down" disabled={disabled || index === count - 1} onClick={() => move(index, index + 1, "down")} />
                      <PositionSelect
                        uid={`${uid}-${index}`}
                        label={
                          <>
                            {t.position}
                            <span className="sr-only">
                              : <bdi>{label}</bdi>
                            </span>
                          </>
                        }
                        index={index}
                        count={count}
                        option={t.positionOption}
                        disabled={disabled || count < 2}
                        onMove={(to) => move(index, to, "position")}
                      />
                    </div>
                    <div className="flex items-end gap-2">
                      <IconButton label={t.duplicate(label)} icon={<Copy />} tooltip={false} data-control="duplicate" disabled={disabled || count >= MAX_FIELDS} onClick={() => duplicate(index)} />
                      <IconButton label={t.remove(label)} icon={<Trash2 />} tooltip={false} data-control="remove" disabled={disabled} onClick={() => setRemoving(index)} />
                    </div>
                  </div>
                </li>
              );
            })}
          </ol>
        )}
        {count >= MAX_FIELDS ? (
          <p className="type-caption text-dr-muted">{t.full(MAX_FIELDS)}</p>
        ) : adding ? (
          <AddForm t={t} types={editorMessages.types} disabled={disabled} onAdd={add} onCancel={() => { setAdding(false); setFocus({ control: "add" }); }} />
        ) : (
          <div>
            <Button type="button" intent="secondary" iconStart={<Plus aria-hidden="true" />} data-requirement-add disabled={disabled} onClick={() => setAdding(true)}>
              {t.add}
            </Button>
          </div>
        )}
        <p className="sr-only" role="status" aria-live="polite" data-requirement-announcement>
          {announcement}
        </p>
      </section>

      {/* The field editor brings its own titled panel ("Field settings"); only the empty state needs one here. */}
      <div className="hidden min-w-0 tablet:block" data-requirement-settings>
        {current ? (
          editor(current, selected, `${uid}-settings`)
        ) : (
          <section aria-labelledby={`${uid}-settings-title`} className="flex flex-col gap-4 rounded-dr-lg border border-dr-border bg-dr-surface p-4 tablet:p-6">
            <h2 id={`${uid}-settings-title`} className="type-section">
              {t.settingsTitle}
            </h2>
            <p className="text-dr-muted">{t.settingsEmpty}</p>
          </section>
        )}
      </div>

      <Drawer open={panelOpen && current !== null} onOpenChange={setPanelOpen}>
        {current && (
          <DrawerContent title={name(current)} closeLabel={t.close} className="max-w-none tablet:hidden">
            {editor(current, selected)}
          </DrawerContent>
        )}
      </Drawer>

      <Dialog open={removing !== null} onOpenChange={(open) => { if (!open) setRemoving(null); }}>
        {removing !== null && fields[removing] && (
          <DialogContent
            size="sm"
            title={t.removeTitle}
            description={t.removeBody(name(fields[removing]!))}
            closeLabel={t.close}
            footer={
              <>
                <DialogClose asChild>
                  <Button type="button" intent="secondary">
                    {t.cancel}
                  </Button>
                </DialogClose>
                <Button type="button" intent="danger" onClick={confirmRemove} data-requirement-remove-confirm>
                  {t.removeConfirm}
                </Button>
              </>
            }
          />
        )}
      </Dialog>
    </div>
  );
}

function PositionSelect({ uid, label, index, count, option, disabled, onMove }: { uid: string; label: ReactNode; index: number; count: number; option: (p: number, n: number) => string; disabled: boolean; onMove: (to: number) => void }) {
  const options = Array.from({ length: count }, (_, i) => ({ value: String(i), label: option(i + 1, count) }));
  return (
    <div data-control-wrapper="position" className="w-28">
      <Select id={`${uid}-position`} label={label} options={options} value={String(index)} disabled={disabled} onValueChange={(value) => onMove(Number(value))} />
    </div>
  );
}

function AddForm({ t, types, disabled, onAdd, onCancel }: { t: RequirementListEditorMessages; types: Record<RequirementType, string>; disabled: boolean; onAdd: (type: RequirementType, label: string) => void; onCancel: () => void }) {
  const [label, setLabel] = useState("");
  const [type, setType] = useState<RequirementType>("short_text");
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => input.current?.focus(), []);
  function submit(event: FormEvent) {
    event.preventDefault();
    onAdd(type, label);
  }
  return (
    <form onSubmit={submit} className="flex flex-col gap-3 rounded-dr-lg border border-dashed border-dr-border p-3 tablet:p-4" data-requirement-add-form>
      <TextField ref={input} label={t.addName} value={label} maxLength={bounds.field.label.maxLength} dir="auto" onChange={(event) => setLabel(event.target.value)} disabled={disabled} />
      <Select label={t.addType} options={bounds.types.map((value) => ({ value, label: types[value] }))} value={type} onValueChange={(value) => setType(value as RequirementType)} disabled={disabled} />
      <div className="flex flex-wrap gap-2">
        <Button type="submit" disabled={disabled} data-requirement-add-submit>
          {t.addSubmit}
        </Button>
        <Button type="button" intent="secondary" onClick={onCancel}>
          {t.cancel}
        </Button>
      </div>
    </form>
  );
}
