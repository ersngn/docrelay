import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { useState } from "react";
import { expect, userEvent, within } from "storybook/test";

import { addOption, createFieldDraft, toFieldInput, type FieldDraft, type RequirementType } from "../../requirement-fields/draft";
import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { FIELD_CONFIG_EDITOR_MESSAGES, FieldConfigEditor, type FieldConfigEditorProps } from "./FieldConfigEditor";

/* Synthetic UI copy only. T01-T02: the shared field editor; the full BUS-12 template builder is T02. */

const TYPES: RequirementType[] = ["file", "short_text", "long_text", "number", "date", "single_choice"];
const LABELS = { tr: ["Vergi levhas\u0131", "Yetkili ad\u0131", "A\u00e7\u0131klama", "Tutar", "Ge\u00e7erlilik tarihi", "\u015eirket t\u00fcr\u00fc"], en: ["Tax certificate", "Contact name", "Notes", "Amount", "Valid until", "Company type"] } as const;

function sample(type: RequirementType, label: string): FieldDraft {
  const draft = createFieldDraft(type, label, [], 1);
  return type === "single_choice" ? addOption(addOption(draft, "Anonim"), "Limited") : draft;
}

function Controlled(props: Omit<FieldConfigEditorProps, "value" | "onChange"> & { initial: FieldDraft }) {
  const { initial, ...rest } = props;
  const [value, setValue] = useState(initial);
  return <FieldConfigEditor {...rest} value={value} onChange={setValue} />;
}

/** The copy of the story's locale global (TR by default; the EN variants below set it to EN). */
function messagesFor(globals: Record<string, unknown>) {
  return FIELD_CONFIG_EDITOR_MESSAGES[storyLocale(globals)];
}

const meta = {
  title: "Forms/FieldConfigEditor",
  component: FieldConfigEditor,
  args: { value: sample("short_text", "Yetkili ad\u0131"), onChange: () => {}, messages: FIELD_CONFIG_EDITOR_MESSAGES.tr },
} satisfies Meta<typeof FieldConfigEditor>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const locale = storyLocale(globals);
    const messages = FIELD_CONFIG_EDITOR_MESSAGES[locale];
    return (
      <MatrixPage title={messages.title}>
        <MatrixSection title={locale === "tr" ? "Alan t\u00fcrleri" : "Field types"}>
          <div className="grid w-full gap-6 desktop:grid-cols-2">
            {TYPES.map((type, i) => (
              <Controlled key={type} initial={sample(type, LABELS[locale][i]!)} messages={messages} />
            ))}
          </div>
        </MatrixSection>
        <MatrixSection title={locale === "tr" ? "Durumlar" : "States"}>
          <div className="grid w-full gap-6 desktop:grid-cols-2">
            <Controlled initial={{ ...sample("number", LABELS[locale][3]!), label: "", config: { type: "number", min: "10", max: "1,5", scale: "0" } }} messages={messages} showValidation />
            <Controlled initial={sample("single_choice", LABELS[locale][5]!)} messages={messages} readOnly />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const AllSixTypes: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => <Controlled initial={sample("short_text", "Ad")} messages={messagesFor(globals)} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    const expectations: Record<RequirementType, string> = {
      file: t.allowedFormats, short_text: t.maxLength, long_text: t.maxLength, number: t.scale, date: t.minDate, single_choice: t.addOption,
    };
    for (const type of TYPES) {
      await userEvent.click(canvas.getByRole("combobox", { name: t.type }));
      await userEvent.click(await within(document.body).findByRole("option", { name: t.types[type] }));
      await expect(canvas.getByRole("combobox", { name: t.type })).toHaveTextContent(t.types[type]);
      await expect(canvas.getAllByText(expectations[type]).length).toBeGreaterThan(0);
    }
  },
};

export const StableKeysOnLabelEdit: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => <Controlled initial={sample("single_choice", "\u015eirket t\u00fcr\u00fc")} messages={messagesFor(globals)} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    await expect(canvas.getByTestId("field-key")).toHaveTextContent("sirket_turu");
    const label = canvas.getByRole("textbox", { name: t.label });
    await userEvent.clear(label);
    await userEvent.type(label, "Firma t\u00fcr\u00fc");
    await expect(canvas.getByTestId("field-key")).toHaveTextContent("sirket_turu");
    const first = canvas.getByRole("textbox", { name: t.optionLabel(1) });
    await userEvent.clear(first);
    await userEvent.type(first, "A.\u015e.");
    await expect(canvas.getByTestId("option-value-0")).toHaveTextContent("anonim");
  },
};

export const OptionKeyboardEditing: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => <Controlled initial={sample("single_choice", "Se\u00e7im")} messages={messagesFor(globals)} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    const add = canvas.getByRole("button", { name: t.addOption });
    add.focus();
    await userEvent.keyboard("{Enter}");
    const third = canvas.getByRole("textbox", { name: t.optionLabel(3) });
    await expect(third).toHaveFocus();
    await userEvent.type(third, "Kooperatif");
    await expect(canvas.getByTestId("option-value-2")).toHaveTextContent("option_3");

    const up = canvas.getByRole("button", { name: t.moveUp(3) });
    up.focus();
    await userEvent.keyboard("{Enter}");
    await expect(canvas.getByRole("textbox", { name: t.optionLabel(2) })).toHaveValue("Kooperatif");
    await expect(canvas.getByRole("button", { name: t.moveUp(2) })).toHaveFocus();
    await expect(canvas.getByRole("button", { name: t.moveUp(1) })).toBeDisabled();

    canvas.getByRole("button", { name: t.removeOption(2) }).focus();
    await userEvent.keyboard("{Enter}");
    await expect(canvas.queryByDisplayValue("Kooperatif")).toBeNull();
    await expect(canvas.getByRole("textbox", { name: t.optionLabel(2) })).toHaveFocus();
  },
};

export const ValidationAssociation: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => (
    <Controlled
      initial={{ ...sample("number", "Tutar"), label: "", config: { type: "number", min: "1e5", max: "", scale: "0" } }}
      messages={messagesFor(globals)}
      showValidation
      serverErrors={[{ path: "helpText", code: "INVALID" }]}
    />
  ),
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    const label = canvas.getByRole("textbox", { name: t.label });
    await expect(label).toHaveAttribute("aria-invalid", "true");
    await expect(label).toHaveAccessibleDescription(expect.stringContaining(t.errors.REQUIRED));
    await expect(canvas.getByRole("textbox", { name: t.min })).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID_FORMAT));
    await expect(canvas.getByRole("textbox", { name: t.helpText })).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID));
  },
};

export const CodePointCounter: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => <Controlled initial={{ ...sample("date", "x"), label: "\ud83d\ude00".repeat(160) }} messages={messagesFor(globals)} showValidation />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const label = canvas.getByRole("textbox", { name: messagesFor(globals).label });
    await expect(label).toHaveAccessibleDescription(expect.stringContaining("160/160"));
    await expect(label).not.toHaveAttribute("aria-invalid");
    await expect(label).toHaveAttribute("dir", "auto");
  },
};

export const ReadOnlyAndDisabled: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => (
    <div className="grid gap-6">
      <Controlled initial={sample("single_choice", "Okunur")} messages={messagesFor(globals)} readOnly />
      <Controlled initial={sample("file", "Kapal\u0131")} messages={messagesFor(globals)} disabled />
    </div>
  ),
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    const labels = canvas.getAllByRole("textbox", { name: t.label });
    await expect(labels[0]).toHaveAttribute("readonly");
    await expect(labels[1]).toBeDisabled();
    await expect(canvas.queryAllByRole("button", { name: t.addOption })).toHaveLength(0);
    for (const box of canvas.getAllByRole("checkbox")) {
      await expect(box).toBeDisabled();
    }
  },
};

export const EnglishCopy: Story = {
  tags: ["no-visual"],
  globals: { locale: "en" },
  render: () => <Controlled initial={sample("file", "Tax certificate")} messages={FIELD_CONFIG_EDITOR_MESSAGES.en} />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("checkbox", { name: "PDF" })).toBeChecked();
    await expect(canvas.getByRole("textbox", { name: FIELD_CONFIG_EDITOR_MESSAGES.en.maxSize })).toHaveValue("25");
  },
};

export const FocusSurvivesMovesToTheEnds: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => <Controlled initial={addOption(sample("single_choice", "Se\u00e7im"), "\u00dc\u00e7")} messages={messagesFor(globals)} />,
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    canvas.getByRole("button", { name: t.moveUp(2) }).focus();
    await userEvent.keyboard("{Enter}");
    await expect(canvas.getByRole("textbox", { name: t.optionLabel(1) })).toHaveValue("Limited");
    await expect(canvas.getByRole("button", { name: t.moveDown(1) })).toHaveFocus();
    canvas.getByRole("button", { name: t.moveDown(2) }).focus();
    await userEvent.keyboard("{Enter}");
    await expect(canvas.getByRole("textbox", { name: t.optionLabel(3) })).toHaveValue("Anonim");
    await expect(canvas.getByRole("button", { name: t.moveUp(3) })).toHaveFocus();
  },
};

export const ServerProblemsAreNeverHidden: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => (
    <Controlled
      initial={sample("file", "Belge")}
      messages={messagesFor(globals)}
      serverErrors={[{ path: "config.allowedMime[0]", code: "INVALID" }, { path: "position", code: "OUT_OF_RANGE" }, { path: "fieldKey", code: "INVALID" }]}
    />
  ),
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    await expect(canvas.getByRole("group", { name: t.allowedFormats })).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID));
    await expect(canvas.getByRole("group", { name: t.fieldKey })).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID));
    await expect(canvas.getByTestId("other-problems")).toHaveTextContent(t.errors.OUT_OF_RANGE);
  },
};

export const ErrorsAreAssociatedAndIdsUnique: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => (
    <div className="grid gap-6">
      <Controlled initial={{ ...sample("file", "A"), config: { type: "file", maxFiles: "1", maxMegabytes: "1", allowedMime: [] } }} messages={messagesFor(globals)} showValidation />
      <Controlled initial={{ ...sample("file", "B"), config: { type: "file", maxFiles: "1", maxMegabytes: "1", allowedMime: [] } }} messages={messagesFor(globals)} showValidation />
      <Controlled initial={{ ...sample("single_choice", "C"), config: { type: "single_choice", options: [{ value: " x", label: "X" }] } }} messages={messagesFor(globals)} showValidation />
      <Controlled initial={{ ...sample("single_choice", "D"), config: { type: "single_choice", options: [] } }} messages={messagesFor(globals)} showValidation />
    </div>
  ),
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    const groups = canvas.getAllByRole("group", { name: t.allowedFormats });
    for (const group of groups) await expect(group).toHaveAccessibleDescription(expect.stringContaining(t.errors.OUT_OF_RANGE));
    const ids = [...canvasElement.querySelectorAll("[id]")].map((e) => e.id);
    await expect(new Set(ids).size).toBe(ids.length);
    await expect(canvas.getByRole("textbox", { name: t.optionLabel(1) })).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID_FORMAT));
    const optionGroups = canvas.getAllByRole("group", { name: t.options });
    await expect(optionGroups[optionGroups.length - 1]).toHaveAccessibleDescription(expect.stringContaining(t.errors.OUT_OF_RANGE));
  },
};

export const MultipleProblemsStayVisible: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => (
    <div className="grid gap-6">
      <Controlled
        initial={sample("single_choice", "Se\u00e7im")}
        messages={messagesFor(globals)}
        serverErrors={[{ path: "config.options[0].label", code: "TOO_LONG" }, { path: "config.options[0].value", code: "INVALID_FORMAT" }]}
      />
      <Controlled
        initial={{ ...sample("file", "Belge"), config: { type: "file", maxFiles: "1", maxMegabytes: "1", allowedMime: ["application/pdf", "image/png", "text/csv"] } }}
        messages={messagesFor(globals)}
        serverErrors={[{ path: "config.allowedMime[0]", code: "INVALID" }, { path: "config.allowedMime[2]", code: "INVALID" }]}
      />
    </div>
  ),
  play: async ({ canvasElement, globals }) => {
    const canvas = within(canvasElement);
    const t = messagesFor(globals);
    const option = canvas.getByRole("textbox", { name: t.optionLabel(1) });
    await expect(option).toHaveAccessibleDescription(expect.stringContaining(t.errors.TOO_LONG));
    await expect(option).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID_FORMAT));
    const formats = canvas.getByRole("group", { name: t.allowedFormats });
    await expect(formats).toHaveAccessibleDescription(expect.stringContaining(`PDF: ${t.errors.INVALID}`));
    await expect(formats).toHaveAccessibleDescription(expect.stringContaining(`CSV: ${t.errors.INVALID}`));
    await expect(canvas.queryByTestId("other-problems")).toBeNull();
  },
};

/** TM-23 (visual/date-bounds.spec.ts): the submitted config of a date field, shown next to the editor. */
function DateBoundsHarness({ messages }: { messages: FieldConfigEditorProps["messages"] }) {
  const [value, setValue] = useState<FieldDraft>({ ...sample("date", "Ge\u00e7erlilik"), config: { type: "date", min: "2025-06-15", max: "" } });
  const result = toFieldInput(value, 0);
  return (
    <div className="grid gap-4">
      <FieldConfigEditor value={value} onChange={setValue} messages={messages} showValidation />
      <pre data-testid="submitted" className="type-caption">{result.ok ? JSON.stringify(result.value.config) : JSON.stringify(result.errors)}</pre>
    </div>
  );
}

export const DateBoundsSubmitted: Story = {
  tags: ["no-visual"],
  render: (_args, { globals }) => <DateBoundsHarness messages={messagesFor(globals)} />,
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByTestId("submitted")).toHaveTextContent('{"schemaVersion":1,"min":"2025-06-15"}');
  },
};

/*
 * T01 acceptance closeout, TM-35: every field-editor story also runs in English, so axe (a11y.test "error") checks
 * both locales, not only EnglishCopy. The variants reuse each story's render and play unchanged with the EN locale
 * global, which also sets <html lang="en"> (preview decorator). They are interaction/accessibility stories and carry
 * the existing `no-visual` tag, written literally on each export because Storybook indexes tags statically; the visual
 * matrix already renders Matrix in both locales from its own locale axis.
 */
function english(story: Story): Story {
  return {
    ...story,
    globals: { ...story.globals, locale: "en" },
    play: async (context) => {
      // Non-vacuous: the page really is English (lang and the editor's own heading) before the story's checks run.
      const { en, tr } = FIELD_CONFIG_EDITOR_MESSAGES;
      await expect(en.title).not.toBe(tr.title);
      await expect(document.documentElement.lang).toBe("en");
      await expect(within(context.canvasElement).getAllByText(en.title).length).toBeGreaterThan(0);
      await expect(within(context.canvasElement).queryAllByText(tr.title)).toHaveLength(0);
      await story.play?.(context);
    },
  };
}

export const MatrixEn: Story = { ...english(Matrix), tags: ["no-visual"] };
export const AllSixTypesEn: Story = { ...english(AllSixTypes), tags: ["no-visual"] };
export const StableKeysOnLabelEditEn: Story = { ...english(StableKeysOnLabelEdit), tags: ["no-visual"] };
export const OptionKeyboardEditingEn: Story = { ...english(OptionKeyboardEditing), tags: ["no-visual"] };
export const ValidationAssociationEn: Story = { ...english(ValidationAssociation), tags: ["no-visual"] };
export const CodePointCounterEn: Story = { ...english(CodePointCounter), tags: ["no-visual"] };
export const ReadOnlyAndDisabledEn: Story = { ...english(ReadOnlyAndDisabled), tags: ["no-visual"] };
export const FocusSurvivesMovesToTheEndsEn: Story = { ...english(FocusSurvivesMovesToTheEnds), tags: ["no-visual"] };
export const ServerProblemsAreNeverHiddenEn: Story = { ...english(ServerProblemsAreNeverHidden), tags: ["no-visual"] };
export const ErrorsAreAssociatedAndIdsUniqueEn: Story = { ...english(ErrorsAreAssociatedAndIdsUnique), tags: ["no-visual"] };
export const MultipleProblemsStayVisibleEn: Story = { ...english(MultipleProblemsStayVisible), tags: ["no-visual"] };
export const DateBoundsSubmittedEn: Story = { ...english(DateBoundsSubmitted), tags: ["no-visual"] };

