import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, fn, userEvent, waitFor, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Select } from "./Select";

const COPY = {
  tr: {
    title: "Seçim listesi", states: "Durum", label: "Hatırlatma sıklığı", placeholder: "Bir seçenek seçin", hint: "Son tarihe kadar uygulanır.", error: "Bir hatırlatma sıklığı seçin.",
    options: [["daily", "Her gün"], ["every3", "3 günde bir"], ["weekly", "Haftada bir, son tarihten önceki son hafta her gün"], ["none", "Hatırlatma gönderme"]],
  },
  en: {
    title: "Select", states: "State", label: "Reminder frequency", placeholder: "Choose an option", hint: "Applies until the due date.", error: "Choose a reminder frequency.",
    options: [["daily", "Every day"], ["every3", "Every 3 days"], ["weekly", "Weekly, then daily in the last week before the due date"], ["none", "Do not send reminders"]],
  },
} as const;

const toOptions = (o: readonly (readonly [string, string])[]) => o.map(([value, label]) => ({ value, label }));

const meta = {
  title: "Forms/Select",
  component: Select,
  args: { label: "Hatırlatma sıklığı", placeholder: "Bir seçenek seçin", options: toOptions(COPY.tr.options), onValueChange: fn() },
} satisfies Meta<typeof Select>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    const options = toOptions(t.options);
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.states}>
          <div className="grid w-full max-w-md gap-4">
            <Select label={t.label} placeholder={t.placeholder} hint={t.hint} options={options} />
            <Select label={t.label} placeholder={t.placeholder} error={t.error} options={options} required />
            <Select label={t.label} options={options} defaultValue="weekly" />
            <Select label={t.label} options={options} defaultValue="daily" disabled />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const KeyboardSelection: Story = {
  tags: ["no-visual"],
  play: async ({ args, canvasElement }) => {
    const trigger = within(canvasElement).getByRole("combobox", { name: "Hatırlatma sıklığı" });
    await userEvent.tab();
    await expect(trigger).toHaveFocus();
    await expect(parseFloat(getComputedStyle(trigger).outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard("{Enter}");
    const listbox = await within(document.body).findByRole("listbox");
    await waitFor(() => expect(within(listbox).getByRole("option", { name: "Her gün" })).toHaveFocus());
    await userEvent.keyboard("{ArrowDown}");
    await userEvent.keyboard("{Enter}");
    await waitFor(() => expect(within(document.body).queryByRole("listbox")).toBeNull());
    await expect(args.onValueChange).toHaveBeenCalledWith("every3");
    await expect(trigger).toHaveTextContent("3 günde bir");
    await expect(trigger).toHaveFocus();
  },
};

export const EscapeClosesAndRestoresFocus: Story = {
  tags: ["no-visual"],
  play: async ({ args, canvasElement }) => {
    const trigger = within(canvasElement).getByRole("combobox", { name: "Hatırlatma sıklığı" });
    trigger.focus();
    await userEvent.keyboard(" ");
    await within(document.body).findByRole("listbox");
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(within(document.body).queryByRole("listbox")).toBeNull());
    await expect(trigger).toHaveFocus();
    await expect(args.onValueChange).not.toHaveBeenCalled();
  },
};

export const ErrorAssociation: Story = {
  tags: ["no-visual"],
  args: { error: "Bir hatırlatma sıklığı seçin.", hint: "Son tarihe kadar uygulanır.", required: true },
  play: async ({ canvasElement }) => {
    const trigger = within(canvasElement).getByRole("combobox", { name: "Hatırlatma sıklığı" });
    await expect(trigger).toHaveAttribute("aria-invalid", "true");
    await expect(trigger).toHaveAttribute("aria-required", "true");
    await expect(trigger).toHaveAccessibleDescription("Bir hatırlatma sıklığı seçin. Son tarihe kadar uygulanır.");
  },
};
