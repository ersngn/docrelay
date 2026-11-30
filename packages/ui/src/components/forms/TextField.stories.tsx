import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { TextField } from "./TextField";

const COPY = {
  tr: { title: "Metin alanı", states: "Durum", sizes: "Boyut", email: "E-posta adresi", placeholder: "ornek@sirket.example", hint: "Bildirimler bu adrese gönderilir.", error: "Geçerli bir e-posta adresi girin.", ws: "Çalışma alanı adı", wsValue: "Örnek Danışmanlık", readOnly: "Çalışma alanı kimliği", disabled: "Fatura ülkesi", lg: "Doğrulama kodu" },
  en: { title: "Text field", states: "State", sizes: "Size", email: "Email address", placeholder: "name@company.example", hint: "Notifications are sent to this address.", error: "Enter a valid email address.", ws: "Workspace name", wsValue: "Example Consulting", readOnly: "Workspace ID", disabled: "Billing country", lg: "Verification code" },
} as const;

const meta = {
  title: "Forms/TextField",
  component: TextField,
  args: { label: "E-posta adresi", type: "email" },
} satisfies Meta<typeof TextField>;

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
            <TextField label={t.email} type="email" placeholder={t.placeholder} hint={t.hint} />
            <TextField label={t.email} type="email" defaultValue="ornek@" error={t.error} required />
            <TextField label={t.ws} defaultValue={t.wsValue} required />
            <TextField label={t.readOnly} defaultValue="ws_7f3a91" readOnly />
            <TextField label={t.disabled} defaultValue="TR" disabled />
          </div>
        </MatrixSection>
        <MatrixSection title={t.sizes}>
          <div className="grid w-full max-w-md gap-4">
            <TextField label={t.lg} size="lg" inputMode="numeric" autoComplete="one-time-code" />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const LabelHintErrorAssociation: Story = {
  tags: ["no-visual"],
  args: { hint: "Bildirimler bu adrese gönderilir.", error: "Geçerli bir e-posta adresi girin.", required: true },
  play: async ({ canvasElement }) => {
    const input = within(canvasElement).getByRole("textbox", { name: "E-posta adresi" });
    await expect(input).toHaveAttribute("aria-invalid", "true");
    await expect(input).toBeRequired();
    await expect(input).toHaveAccessibleDescription("Geçerli bir e-posta adresi girin. Bildirimler bu adrese gönderilir.");
  },
};

export const KeyboardTypingAndFocus: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const input = within(canvasElement).getByRole("textbox", { name: "E-posta adresi" });
    await userEvent.tab();
    await expect(input).toHaveFocus();
    const s = getComputedStyle(input);
    await expect(s.outlineStyle).not.toBe("none");
    await expect(parseFloat(s.outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard("ornek@sirket.example");
    await expect(input).toHaveValue("ornek@sirket.example");
    await expect(input).not.toHaveAttribute("aria-invalid");
  },
};

export const ReadOnlyAndDisabled: Story = {
  tags: ["no-visual"],
  render: () => (
    <div>
      <TextField label="Kimlik" defaultValue="ws_7f3a91" readOnly />
      <TextField label="Ülke" defaultValue="TR" disabled />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("textbox", { name: "Kimlik" })).toHaveAttribute("readonly");
    await expect(canvas.getByRole("textbox", { name: "Ülke" })).toBeDisabled();
  },
};
