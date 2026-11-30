import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, fn, userEvent, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Switch } from "./Switch";

const COPY = {
  tr: { title: "Anahtar", states: "Durum", label: "Otomatik hatırlatmalar", description: "Değişiklik hemen uygulanır.", disabled: "Teslim raporu (yönetici gerekli)" },
  en: { title: "Switch", states: "State", label: "Automatic reminders", description: "Changes apply immediately.", disabled: "Delivery report (administrator required)" },
} as const;

const meta = {
  title: "Forms/Switch",
  component: Switch,
  args: { label: "Otomatik hatırlatmalar", onCheckedChange: fn() },
} satisfies Meta<typeof Switch>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.states}>
          <div className="grid w-full max-w-md gap-3">
            <Switch label={t.label} description={t.description} />
            <Switch label={t.label} description={t.description} defaultChecked />
            <Switch label={t.disabled} disabled />
            <Switch label={t.disabled} disabled defaultChecked />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const SpaceToggles: Story = {
  tags: ["no-visual"],
  args: { description: "Değişiklik hemen uygulanır." },
  play: async ({ args, canvasElement }) => {
    const toggle = within(canvasElement).getByRole("switch", { name: "Otomatik hatırlatmalar" });
    await expect(toggle).toHaveAccessibleDescription("Değişiklik hemen uygulanır.");
    await userEvent.tab();
    await expect(toggle).toHaveFocus();
    await expect(parseFloat(getComputedStyle(toggle).outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard(" ");
    await expect(toggle).toHaveAttribute("aria-checked", "true");
    await userEvent.keyboard("{Enter}");
    await expect(toggle).toHaveAttribute("aria-checked", "false");
    await expect(args.onCheckedChange).toHaveBeenCalledTimes(2);
  },
};

export const DisabledLabelLooksDisabled: Story = {
  tags: ["no-visual"],
  render: () => (
    <div>
      <Switch label="Açık ayar" />
      <Switch label="Kapalı ayar" disabled />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const color = (text: string) => getComputedStyle(canvas.getByText(text, { selector: "label" })).color;
    await expect(color("Kapalı ayar")).not.toBe(color("Açık ayar"));
  },
};
