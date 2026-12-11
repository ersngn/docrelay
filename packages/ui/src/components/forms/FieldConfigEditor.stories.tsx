import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { useState } from "react";
import { expect, userEvent, within } from "storybook/test";

import { addOption, createFieldDraft, type FieldDraft, type RequirementType } from "../../requirement-fields/draft";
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
  render: (args) => <Controlled initial={sample("short_text", "Ad")} messages={args.messages} />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const t = FIELD_CONFIG_EDITOR_MESSAGES.tr;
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
  render: (args) => <Controlled initial={sample("single_choice", "\u015eirket t\u00fcr\u00fc")} messages={args.messages} />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const t = FIELD_CONFIG_EDITOR_MESSAGES.tr;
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
  render: (args) => <Controlled initial={sample("single_choice", "Se\u00e7im")} messages={args.messages} />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const t = FIELD_CONFIG_EDITOR_MESSAGES.tr;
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
  render: (args) => (
    <Controlled
      initial={{ ...sample("number", "Tutar"), label: "", config: { type: "number", min: "1e5", max: "", scale: "0" } }}
      messages={args.messages}
      showValidation
      serverErrors={[{ path: "helpText", code: "INVALID" }]}
    />
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const t = FIELD_CONFIG_EDITOR_MESSAGES.tr;
    const label = canvas.getByRole("textbox", { name: t.label });
    await expect(label).toHaveAttribute("aria-invalid", "true");
    await expect(label).toHaveAccessibleDescription(expect.stringContaining(t.errors.REQUIRED));
    await expect(canvas.getByRole("textbox", { name: t.min })).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID_FORMAT));
    await expect(canvas.getByRole("textbox", { name: t.helpText })).toHaveAccessibleDescription(expect.stringContaining(t.errors.INVALID));
  },
};

export const CodePointCounter: Story = {
  tags: ["no-visual"],
  render: (args) => <Controlled initial={{ ...sample("date", "x"), label: "\ud83d\ude00".repeat(160) }} messages={args.messages} showValidation />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const label = canvas.getByRole("textbox", { name: FIELD_CONFIG_EDITOR_MESSAGES.tr.label });
    await expect(label).toHaveAccessibleDescription(expect.stringContaining("160/160"));
    await expect(label).not.toHaveAttribute("aria-invalid");
    await expect(label).toHaveAttribute("dir", "auto");
  },
};

export const ReadOnlyAndDisabled: Story = {
  tags: ["no-visual"],
  render: (args) => (
    <div className="grid gap-6">
      <Controlled initial={sample("single_choice", "Okunur")} messages={args.messages} readOnly />
      <Controlled initial={sample("file", "Kapal\u0131")} messages={args.messages} disabled />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const t = FIELD_CONFIG_EDITOR_MESSAGES.tr;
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
