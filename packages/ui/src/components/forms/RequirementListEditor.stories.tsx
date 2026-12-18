import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { useState } from "react";
import { expect, userEvent, waitFor, within } from "storybook/test";

import { addOption, type FieldDraft } from "../../requirement-fields/draft";
import { addField } from "../../requirement-fields/list";
import type { FieldErrorCode } from "../../requirement-fields/text";
import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { FIELD_CONFIG_EDITOR_MESSAGES } from "./FieldConfigEditor";
import { REQUIREMENT_LIST_EDITOR_MESSAGES, RequirementListEditor, type RequirementListEditorProps } from "./RequirementListEditor";
import { TextField } from "./TextField";

/* Synthetic UI copy only. T02-T02: the requirement list of the BUS-12 template builder (owner decisions D2, D3). */

const LABELS = {
  tr: ["Ticaret sicil gazetesi", "Yetkili adı", "Şirket türü"],
  en: ["Trade registry gazette", "Contact name", "Company type"],
} as const;

function sample(locale: "tr" | "en"): FieldDraft[] {
  const [a, b, c] = LABELS[locale];
  let fields = addField(addField(addField([], "file", a), "short_text", b), "single_choice", c);
  fields = fields.map((f, i) => (i === 1 ? { ...f, isRequired: false } : f));
  fields[2] = addOption(addOption(fields[2]!, locale === "tr" ? "Anonim" : "Corporation"), locale === "tr" ? "Limited" : "Limited");
  return fields;
}

type Problems = RequirementListEditorProps["problems"];

function Controlled({ locale, initial, problems, details }: { locale: "tr" | "en"; initial: FieldDraft[]; problems?: Problems; details?: boolean }) {
  const [fields, setFields] = useState(initial);
  const [name, setName] = useState(locale === "tr" ? "Tedarikçi kaydı" : "Supplier onboarding");
  return (
    <RequirementListEditor
      fields={fields}
      onChange={setFields}
      messages={REQUIREMENT_LIST_EDITOR_MESSAGES[locale]}
      editorMessages={FIELD_CONFIG_EDITOR_MESSAGES[locale]}
      problems={problems}
      detailsTitle={details ? (locale === "tr" ? "Şablon bilgileri" : "Template details") : undefined}
      details={details ? <TextField label={locale === "tr" ? "Şablon adı" : "Template name"} value={name} onChange={(e) => setName(e.target.value)} /> : undefined}
    />
  );
}

/** The server problem of the second sample card, keyed by its fieldKey (as the builder maps `fields[1].label`). */
const problemsFor = (locale: "tr" | "en"): Problems => new Map<string, { path: string; code: FieldErrorCode }[]>([[sample(locale)[1]!.fieldKey, [{ path: "label", code: "REQUIRED" }]]]);

const meta = {
  title: "Forms/RequirementListEditor",
  component: RequirementListEditor,
  args: {
    fields: sample("tr"),
    onChange: () => {},
    messages: REQUIREMENT_LIST_EDITOR_MESSAGES.tr,
    editorMessages: FIELD_CONFIG_EDITOR_MESSAGES.tr,
  },
} satisfies Meta<typeof RequirementListEditor>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const locale = storyLocale(globals);
    const t = REQUIREMENT_LIST_EDITOR_MESSAGES[locale];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={locale === "tr" ? "Gereksinimler ve ayarlar" : "Requirements and settings"}>
          <Controlled locale={locale} initial={sample(locale)} details />
        </MatrixSection>
        <MatrixSection title={locale === "tr" ? "Sunucu sorunu olan kart" : "Card with a server problem"}>
          <Controlled locale={locale} initial={sample(locale).map((f, i) => (i === 1 ? { ...f, label: "" } : f))} problems={problemsFor(locale)} />
        </MatrixSection>
        <MatrixSection title={locale === "tr" ? "Boş liste" : "Empty list"}>
          <Controlled locale={locale} initial={[]} />
        </MatrixSection>
      </MatrixPage>
    );
  },
};

const t = (globals: Record<string, unknown>) => REQUIREMENT_LIST_EDITOR_MESSAGES[storyLocale(globals)];
const order = (canvasElement: HTMLElement) => [...canvasElement.querySelectorAll("[data-requirement]")].map((el) => el.getAttribute("data-requirement"));
const announcement = (canvasElement: HTMLElement) => canvasElement.querySelector("[data-requirement-announcement]")!;

/** UI-3 / D3: keyboard reordering keeps keys, keeps focus on the moved card's control and announces the position. */
const keyboardReorder: Story = {
  render: (_args, { globals }) => <Controlled locale={storyLocale(globals)} initial={sample(storyLocale(globals))} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const m = t(globals);
    const [a, b, c] = LABELS[storyLocale(globals)];
    const before = order(canvasElement);
    canvas.getByRole("button", { name: m.moveDown(a) }).focus();
    await userEvent.keyboard("{Enter}");
    await expect(order(canvasElement)).toEqual([before[1], before[0], before[2]]);
    await expect(canvas.getByRole("button", { name: m.moveDown(a) })).toHaveFocus();
    await waitFor(() => expect(announcement(canvasElement)).toHaveTextContent(m.announceMoved(2, 3)));
    await userEvent.keyboard("{Enter}");
    await expect(order(canvasElement)).toEqual([before[1], before[2], before[0]]);
    // Its "Move down" is now disabled at the end: focus moved to "Move up" on the same card, never lost.
    await expect(canvas.getByRole("button", { name: m.moveDown(a) })).toBeDisabled();
    await expect(canvas.getByRole("button", { name: m.moveUp(a) })).toHaveFocus();
    await expect(canvas.getByRole("button", { name: m.moveUp(b) })).toBeDisabled();
    await waitFor(() => expect(announcement(canvasElement)).toHaveTextContent(m.announceMoved(3, 3)));
    await expect(canvas.getByRole("button", { name: m.moveUp(c) })).toBeEnabled();
  },
};

/** UI-3 / D3: "Move to position" moves a card in one step and keeps focus on its select. */
const moveToPosition: Story = {
  render: (_args, { globals }) => <Controlled locale={storyLocale(globals)} initial={sample(storyLocale(globals))} />,
  play: async ({ canvasElement, globals }) => {
    const m = t(globals);
    const before = order(canvasElement);
    const third = canvasElement.querySelector<HTMLElement>(`[data-requirement="${before[2]}"]`)!;
    await userEvent.click(within(third).getByRole("combobox", { name: new RegExp(`^${m.position}`) }));
    await userEvent.click(await within(document.body).findByRole("option", { name: m.positionOption(1, 3) }));
    await expect(order(canvasElement)).toEqual([before[2], before[0], before[1]]);
    const moved = canvasElement.querySelector<HTMLElement>(`[data-requirement="${before[2]}"]`)!;
    await waitFor(() => expect(within(moved).getByRole("combobox", { name: new RegExp(`^${m.position}`) })).toHaveFocus());
    await waitFor(() => expect(announcement(canvasElement)).toHaveTextContent(m.announceMoved(1, 3)));
  },
};

/** §13: a duplicate gets a new fieldKey and focus; the original is unchanged. */
const duplicateGetsNewKey: Story = {
  render: (_args, { globals }) => <Controlled locale={storyLocale(globals)} initial={sample(storyLocale(globals))} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const m = t(globals);
    const [a] = LABELS[storyLocale(globals)];
    const before = order(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: m.duplicate(a) }));
    const after = order(canvasElement);
    await expect(after).toHaveLength(4);
    await expect(after[0]).toBe(before[0]);
    await expect(after[1]).toBe(`${before[0]}_2`);
    await expect(new Set(after).size).toBe(4);
    const copy = canvasElement.querySelector<HTMLElement>(`[data-requirement="${after[1]}"] [data-control="select"]`)!;
    await expect(copy).toHaveFocus();
    await expect(copy).toHaveAttribute("aria-current", "true");
  },
};

/** §13: removal asks first; cancelling changes nothing; confirming removes it and focus moves to the next card. */
const removeWithConfirmation: Story = {
  render: (_args, { globals }) => <Controlled locale={storyLocale(globals)} initial={sample(storyLocale(globals))} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const body = within(document.body);
    const m = t(globals);
    const [, b, c] = LABELS[storyLocale(globals)];
    await userEvent.click(canvas.getByRole("button", { name: m.remove(b) }));
    const dialog = await body.findByRole("dialog", { name: m.removeTitle });
    await userEvent.click(within(dialog).getByRole("button", { name: m.cancel }));
    await expect(order(canvasElement)).toHaveLength(3);
    await userEvent.click(canvas.getByRole("button", { name: m.remove(b) }));
    await userEvent.click(within(await body.findByRole("dialog", { name: m.removeTitle })).getByRole("button", { name: m.removeConfirm }));
    await expect(order(canvasElement)).toHaveLength(2);
    await waitFor(() => expect(canvas.getByRole("button", { name: `${m.editSettings}: ${c}` })).toHaveFocus());
    await waitFor(() => expect(announcement(canvasElement)).toHaveTextContent(m.announceRemoved(b)));
  },
};

/** §13: adding asks for a name and type; the key comes from the name; the new card is selected and focused. */
const addRequirement: Story = {
  render: (_args, { globals }) => <Controlled locale={storyLocale(globals)} initial={[]} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const m = t(globals);
    await expect(canvas.getByText(m.empty)).toBeVisible();
    await userEvent.click(canvas.getByRole("button", { name: m.add }));
    const name = canvas.getByRole("textbox", { name: m.addName });
    await expect(name).toHaveFocus();
    await userEvent.type(name, "Vergi levhası");
    await userEvent.click(canvas.getByRole("button", { name: m.addSubmit }));
    await expect(order(canvasElement)).toEqual(["vergi_levhasi"]);
    await expect(canvas.getByRole("button", { name: `${m.editSettings}: Vergi levhası` })).toHaveFocus();
    await waitFor(() => expect(announcement(canvasElement)).toHaveTextContent(m.announceAdded("Vergi levhası")));
    const settings = canvasElement.querySelector<HTMLElement>("[data-requirement-settings]")!;
    await expect(within(settings).getByRole("textbox", { name: FIELD_CONFIG_EDITOR_MESSAGES[storyLocale(globals)].label })).toHaveValue("Vergi levhası");
  },
};

/** UI-1: a server problem at fields[1] marks that card and is shown in its settings. */
const serverProblemsOnTheirCard: Story = {
  render: (_args, { globals }) => <Controlled locale={storyLocale(globals)} initial={sample(storyLocale(globals)).map((f, i) => (i === 1 ? { ...f, label: "" } : f))} problems={problemsFor(storyLocale(globals))} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const m = t(globals);
    const cards = canvasElement.querySelectorAll<HTMLElement>("[data-requirement]");
    await expect(within(cards[1]!).getByText(m.hasProblems)).toBeVisible();
    await expect(within(cards[0]!).queryByText(m.hasProblems)).toBeNull();
    await userEvent.click(canvas.getByRole("button", { name: `${m.editSettings}: ${m.untitled}` }));
    const settings = canvasElement.querySelector<HTMLElement>("[data-requirement-settings]")!;
    await expect(within(settings).getByText(FIELD_CONFIG_EDITOR_MESSAGES[storyLocale(globals)].errors.REQUIRED)).toBeVisible();
    // The marker belongs to the card (its fieldKey), not to the index: after moving the card up it moves with it.
    const key = cards[1]!.getAttribute("data-requirement")!;
    await userEvent.click(within(cards[1]!).getByRole("button", { name: m.moveUp(m.untitled) }));
    const moved = canvasElement.querySelectorAll<HTMLElement>("[data-requirement]");
    await expect(moved[0]!.getAttribute("data-requirement")).toBe(key);
    await expect(within(moved[0]!).getByText(m.hasProblems)).toBeVisible();
    await expect(within(moved[1]!).queryByText(m.hasProblems)).toBeNull();
  },
};

/** Pins a story to one locale and checks, before its own play, that the page really is in that locale. */
function inLocale(story: Story, locale: "tr" | "en"): Story {
  return {
    ...story,
    globals: { ...story.globals, locale },
    play: async (context) => {
      const other = locale === "tr" ? "en" : "tr";
      await expect(document.documentElement.lang).toBe(locale);
      await expect(within(context.canvasElement).queryAllByText(REQUIREMENT_LIST_EDITOR_MESSAGES[other].add)).toHaveLength(0);
      await story.play?.(context);
    },
  };
}
const turkish = (story: Story): Story => inLocale(story, "tr");
const english = (story: Story): Story => inLocale(story, "en");

export const MatrixTr: Story = { ...turkish(Matrix), tags: ["no-visual"] };
export const MatrixEn: Story = { ...english(Matrix), tags: ["no-visual"] };
export const KeyboardReorder: Story = { ...turkish(keyboardReorder), tags: ["no-visual"] };
export const KeyboardReorderEn: Story = { ...english(keyboardReorder), tags: ["no-visual"] };
export const MoveToPosition: Story = { ...turkish(moveToPosition), tags: ["no-visual"] };
export const MoveToPositionEn: Story = { ...english(moveToPosition), tags: ["no-visual"] };
export const DuplicateGetsNewKey: Story = { ...turkish(duplicateGetsNewKey), tags: ["no-visual"] };
export const DuplicateGetsNewKeyEn: Story = { ...english(duplicateGetsNewKey), tags: ["no-visual"] };
export const RemoveWithConfirmation: Story = { ...turkish(removeWithConfirmation), tags: ["no-visual"] };
export const RemoveWithConfirmationEn: Story = { ...english(removeWithConfirmation), tags: ["no-visual"] };
export const AddRequirement: Story = { ...turkish(addRequirement), tags: ["no-visual"] };
export const AddRequirementEn: Story = { ...english(addRequirement), tags: ["no-visual"] };
export const ServerProblemsOnTheirCard: Story = { ...turkish(serverProblemsOnTheirCard), tags: ["no-visual"] };
export const ServerProblemsOnTheirCardEn: Story = { ...english(serverProblemsOnTheirCard), tags: ["no-visual"] };
