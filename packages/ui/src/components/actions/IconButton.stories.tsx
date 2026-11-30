import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { Bold, Pencil, Plus, Trash2 } from "lucide-react";
import { useState } from "react";
import { expect, fn, userEvent, waitFor, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { IconButton } from "./IconButton";

const COPY = {
  tr: { title: "Simge düğmesi", sizes: "Boyut", intents: "Amaç", states: "Durum", add: "Gereksinim ekle", edit: "Düzenle", remove: "Kaldır", bold: "Kalın", disabled: "Düzenleme kapalı" },
  en: { title: "Icon button", sizes: "Size", intents: "Intent", states: "State", add: "Add requirement", edit: "Edit", remove: "Remove", bold: "Bold", disabled: "Editing unavailable" },
} as const;

const meta = {
  title: "Actions/IconButton",
  component: IconButton,
  args: { label: "Düzenle", icon: <Pencil />, onClick: fn() },
} satisfies Meta<typeof IconButton>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.sizes}>
          <IconButton size="sm" label={t.add} icon={<Plus />} />
          <IconButton size="md" label={t.add} icon={<Plus />} />
          <IconButton size="lg" label={t.add} icon={<Plus />} />
        </MatrixSection>
        <MatrixSection title={t.intents}>
          <IconButton intent="secondary" label={t.edit} icon={<Pencil />} />
          <IconButton intent="ghost" label={t.edit} icon={<Pencil />} />
          <IconButton intent="primary" label={t.add} icon={<Plus />} />
          <IconButton intent="danger" label={t.remove} icon={<Trash2 />} />
        </MatrixSection>
        <MatrixSection title={t.states}>
          <IconButton label={t.bold} icon={<Bold />} pressed />
          <IconButton label={t.bold} icon={<Bold />} pressed={false} />
          <IconButton label={t.disabled} icon={<Pencil />} disabled />
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const NameAndTooltip: Story = {
  tags: ["no-visual"],
  play: async ({ args, canvasElement }) => {
    const button = within(canvasElement).getByRole("button", { name: "Düzenle" });
    await expect(button.querySelector("svg")).toHaveAttribute("aria-hidden", "true");
    await userEvent.tab();
    await expect(button).toHaveFocus();
    await waitFor(() => expect(within(document.body).getByRole("tooltip")).toHaveTextContent("Düzenle"));
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(within(document.body).queryByRole("tooltip")).toBeNull());
    await userEvent.keyboard("{Enter}");
    await expect(args.onClick).toHaveBeenCalledTimes(1);
  },
};

function ToggleExample() {
  const [on, setOn] = useState(false);
  return <IconButton label="Kalın" icon={<Bold />} pressed={on} onClick={() => setOn((v) => !v)} />;
}

export const ToggleUsesAriaPressed: Story = {
  tags: ["no-visual"],
  render: () => <ToggleExample />,
  play: async ({ canvasElement }) => {
    const button = within(canvasElement).getByRole("button", { name: "Kalın" });
    await expect(button).toHaveAttribute("aria-pressed", "false");
    await userEvent.click(button);
    await expect(button).toHaveAttribute("aria-pressed", "true");
  },
};

const ICON_REASON = "Düzenleme yalnızca taslak koleksiyonlarda yapılabilir.";
const iconUnavailable = fn();

export const DisabledReasonNameAndExplanation: Story = {
  tags: ["no-visual"],
  render: () => <IconButton label="Düzenle" icon={<Pencil />} disabled disabledReason={ICON_REASON} onClick={iconUnavailable} />,
  play: async ({ canvasElement }) => {
    iconUnavailable.mockClear();
    const button = within(canvasElement).getByRole("button", { name: "Düzenle" });
    await expect(button).toHaveAccessibleName("Düzenle");
    await expect(button).toHaveAccessibleDescription(ICON_REASON);
    await expect(button).toHaveAttribute("aria-disabled", "true");
    await expect(button).not.toBeDisabled();
    await userEvent.tab();
    await expect(button).toHaveFocus();
    await waitFor(() => {
      const tip = within(document.body).getByRole("tooltip");
      expect(tip).toHaveTextContent("Düzenle");
      expect(tip).toHaveTextContent(ICON_REASON);
    });
    await userEvent.keyboard("{Enter}");
    await userEvent.keyboard(" ");
    await userEvent.click(button);
    await expect(iconUnavailable).not.toHaveBeenCalled();
  },
};
