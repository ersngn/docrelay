import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Textarea } from "./Textarea";

const COPY = {
  tr: { title: "Çok satırlı metin", states: "Durum", label: "Ret nedeni", hint: "Alıcı bu açıklamayı görür.", error: "Ret nedeni zorunludur.", note: "İç not", value: "Belgenin son sayfası okunamıyor; lütfen tüm sayfaları içeren yeni bir tarama yükleyin." },
  en: { title: "Textarea", states: "State", label: "Rejection reason", hint: "The recipient sees this explanation.", error: "A rejection reason is required.", note: "Internal note", value: "The last page of the document is unreadable; please upload a new scan with all pages." },
} as const;

const meta = {
  title: "Forms/Textarea",
  component: Textarea,
  args: { label: "Ret nedeni" },
} satisfies Meta<typeof Textarea>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.states}>
          <div className="grid w-full max-w-md gap-4">
            <Textarea label={t.label} hint={t.hint} required />
            <Textarea label={t.label} error={t.error} required />
            <Textarea label={t.note} defaultValue={t.value} readOnly />
            <Textarea label={t.note} defaultValue={t.value} disabled />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const MinimumHeightAndAssociation: Story = {
  tags: ["no-visual"],
  args: { hint: "Alıcı bu açıklamayı görür.", error: "Ret nedeni zorunludur.", required: true },
  play: async ({ canvasElement }) => {
    const area = within(canvasElement).getByRole("textbox", { name: "Ret nedeni" });
    await expect(area.getBoundingClientRect().height).toBeGreaterThanOrEqual(96);
    await expect(area).toHaveAttribute("aria-invalid", "true");
    await expect(area).toHaveAccessibleDescription("Ret nedeni zorunludur. Alıcı bu açıklamayı görür.");
    await userEvent.click(area);
    await userEvent.keyboard("Satır 1{Enter}Satır 2");
    await expect(area).toHaveValue("Satır 1\nSatır 2");
  },
};
