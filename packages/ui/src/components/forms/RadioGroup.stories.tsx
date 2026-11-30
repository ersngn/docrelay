import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, fn, userEvent, waitFor, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { RadioGroup } from "./RadioGroup";

const COPY = {
  tr: {
    title: "Radyo grubu", states: "Durum", legend: "Teslim yöntemi", hint: "Alıcı bu yöntemle davet edilir.", error: "Bir teslim yöntemi seçin.",
    options: [
      { value: "email", label: "E-posta", description: "Bağlantı alıcının e-posta adresine gönderilir." },
      { value: "link", label: "Paylaşılabilir bağlantı", description: "Bağlantıyı kendiniz iletirsiniz." },
      { value: "sms", label: "SMS", description: "Planınızda kullanılamaz.", disabled: true },
    ],
  },
  en: {
    title: "Radio group", states: "State", legend: "Delivery method", hint: "The recipient is invited this way.", error: "Choose a delivery method.",
    options: [
      { value: "email", label: "Email", description: "The link is sent to the recipient's email address." },
      { value: "link", label: "Shareable link", description: "You pass the link on yourself." },
      { value: "sms", label: "SMS", description: "Not available in your plan.", disabled: true },
    ],
  },
} as const;

const meta = {
  title: "Forms/RadioGroup",
  component: RadioGroup,
  args: { legend: "Teslim yöntemi", options: [...COPY.tr.options], onValueChange: fn() },
} satisfies Meta<typeof RadioGroup>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.states}>
          <div className="grid w-full max-w-md gap-6">
            <RadioGroup legend={t.legend} hint={t.hint} options={[...t.options]} defaultValue="email" />
            <RadioGroup legend={t.legend} error={t.error} options={[...t.options]} required />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const ArrowKeysMoveSelection: Story = {
  tags: ["no-visual"],
  args: { defaultValue: "email" },
  play: async ({ args, canvasElement }) => {
    const canvas = within(canvasElement);
    const group = canvas.getByRole("radiogroup", { name: "Teslim yöntemi" });
    await expect(group).toBeInTheDocument();
    await userEvent.tab();
    const email = canvas.getByRole("radio", { name: /E-posta/ });
    await expect(email).toHaveFocus();
    await expect(parseFloat(getComputedStyle(email).outlineWidth)).toBeGreaterThanOrEqual(2);
    // Radix moves roving focus in a timeout and selects while the arrow key is still down, so the key
    // is held (as a real key press is) and released after focus moves.
    await userEvent.keyboard("{ArrowDown>}");
    const link = canvas.getByRole("radio", { name: /Paylaşılabilir bağlantı/ });
    await waitFor(() => expect(link).toHaveFocus());
    await userEvent.keyboard("{/ArrowDown}");
    await expect(link).toBeChecked();
    await expect(args.onValueChange).toHaveBeenLastCalledWith("link");
    // Disabled options are skipped by arrow navigation.
    await userEvent.keyboard("{ArrowDown>}");
    await waitFor(() => expect(email).toHaveFocus());
    await userEvent.keyboard("{/ArrowDown}");
    await expect(canvas.getByRole("radio", { name: /SMS/ })).toBeDisabled();
  },
};

export const ErrorAssociation: Story = {
  tags: ["no-visual"],
  args: { hint: "Alıcı bu yöntemle davet edilir.", error: "Bir teslim yöntemi seçin.", required: true },
  play: async ({ canvasElement }) => {
    const group = within(canvasElement).getByRole("radiogroup", { name: "Teslim yöntemi" });
    await expect(group).toHaveAttribute("aria-invalid", "true");
    await expect(group).toHaveAttribute("aria-required", "true");
    await expect(group).toHaveAccessibleDescription("Bir teslim yöntemi seçin. Alıcı bu yöntemle davet edilir.");
    await expect(within(canvasElement).getByRole("radio", { name: /E-posta/ })).toHaveAccessibleDescription("Bağlantı alıcının e-posta adresine gönderilir.");
  },
};

export const DisabledOptionLooksDisabled: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const color = (text: string) => getComputedStyle(canvas.getByText(text, { selector: "label" })).color;
    // Disabled is shown by the disabled-text token, not only by the missing pointer.
    await expect(color("SMS")).not.toBe(color("E-posta"));
  },
};
