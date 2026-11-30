import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Field } from "./Field";

const COPY = {
  tr: { title: "Alan", label: "Vergi numarası", hint: "10 haneli numara; boşluk kullanmayın.", error: "Vergi numarası 10 haneli olmalıdır.", states: "Durum" },
  en: { title: "Field", label: "Tax number", hint: "10-digit number without spaces.", error: "The tax number must have 10 digits.", states: "State" },
} as const;

const meta = {
  title: "Forms/Field",
  component: Field,
  args: { label: "Vergi numarası", children: (control) => <input {...control} className="border border-dr-control" /> },
} satisfies Meta<typeof Field>;

export default meta;
type Story = StoryObj<typeof meta>;

const control = "min-h-10 w-full rounded-dr-md border border-dr-control bg-dr-surface px-3 type-body";

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.states}>
          <div className="grid w-full max-w-md gap-4">
            <Field label={t.label} hint={t.hint}>
              {(c) => <input {...c} className={control} inputMode="numeric" />}
            </Field>
            <Field label={t.label} hint={t.hint} error={t.error} required>
              {(c) => <input {...c} className={control} inputMode="numeric" defaultValue="12345" />}
            </Field>
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const RenderPropWiresIds: Story = {
  tags: ["no-visual"],
  render: () => (
    <Field label="Vergi numarası" hint="10 haneli numara" error="Geçersiz numara" required>
      {(c) => <input {...c} />}
    </Field>
  ),
  play: async ({ canvasElement }) => {
    const input = within(canvasElement).getByLabelText(/Vergi numarası/);
    await expect(input).toHaveAttribute("aria-invalid", "true");
    await expect(input).toBeRequired();
    await expect(input).toHaveAccessibleDescription("Geçersiz numara 10 haneli numara");
    // The required asterisk is visual only; the native attribute carries the meaning.
    await expect(input).toHaveAccessibleName("Vergi numarası");
  },
};
