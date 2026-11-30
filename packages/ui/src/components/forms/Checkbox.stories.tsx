import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, fn, userEvent, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Checkbox } from "./Checkbox";

const COPY = {
  tr: { title: "Onay kutusu", states: "Durum", keep: "Oturumumu açık tut", all: "Tümünü seç (3 / 5 seçili)", terms: "Aydınlatma metnini okudum", termsHint: "Bu onay, belge yüklemeden önce zorunludur.", termsError: "Devam etmek için onay verin.", disabled: "Otomatik arşivleme (planınızda yok)" },
  en: { title: "Checkbox", states: "State", keep: "Keep me signed in", all: "Select all (3 of 5 selected)", terms: "I have read the privacy notice", termsHint: "This confirmation is required before uploading documents.", termsError: "Confirm to continue.", disabled: "Automatic archiving (not in your plan)" },
} as const;

const meta = {
  title: "Forms/Checkbox",
  component: Checkbox,
  args: { label: "Oturumumu açık tut", onCheckedChange: fn() },
} satisfies Meta<typeof Checkbox>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.states}>
          <div className="grid w-full max-w-md gap-2">
            <Checkbox label={t.keep} />
            <Checkbox label={t.keep} defaultChecked />
            <Checkbox label={t.all} checked="indeterminate" />
            <Checkbox label={t.terms} hint={t.termsHint} error={t.termsError} required />
            <Checkbox label={t.disabled} disabled />
            <Checkbox label={t.disabled} disabled defaultChecked />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const SpaceAndLabelToggle: Story = {
  tags: ["no-visual"],
  play: async ({ args, canvasElement }) => {
    const canvas = within(canvasElement);
    const box = canvas.getByRole("checkbox", { name: "Oturumumu açık tut" });
    await userEvent.tab();
    await expect(box).toHaveFocus();
    await expect(parseFloat(getComputedStyle(box).outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard(" ");
    await expect(box).toHaveAttribute("aria-checked", "true");
    await userEvent.click(canvas.getByText("Oturumumu açık tut"));
    await expect(box).toHaveAttribute("aria-checked", "false");
    await expect(args.onCheckedChange).toHaveBeenCalledTimes(2);
  },
};

export const MixedState: Story = {
  tags: ["no-visual"],
  args: { label: "Tümünü seç", checked: "indeterminate" },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByRole("checkbox", { name: "Tümünü seç" })).toHaveAttribute("aria-checked", "mixed");
  },
};

export const ErrorAssociation: Story = {
  tags: ["no-visual"],
  args: { label: "Aydınlatma metnini okudum", hint: "Bu onay zorunludur.", error: "Devam etmek için onay verin.", required: true },
  play: async ({ canvasElement }) => {
    const box = within(canvasElement).getByRole("checkbox", { name: "Aydınlatma metnini okudum" });
    await expect(box).toHaveAttribute("aria-invalid", "true");
    await expect(box).toHaveAttribute("aria-required", "true");
    await expect(box).toHaveAccessibleDescription("Devam etmek için onay verin. Bu onay zorunludur.");
  },
};

export const UncontrolledIndeterminate: Story = {
  tags: ["no-visual"],
  args: { label: "Tümünü seç", defaultChecked: "indeterminate" },
  play: async ({ canvasElement }) => {
    const box = within(canvasElement).getByRole("checkbox", { name: "Tümünü seç" });
    const shown = () => [...box.querySelectorAll("svg[data-icon]")].filter((s) => getComputedStyle(s).display !== "none").map((s) => s.getAttribute("data-icon"));
    await expect(box).toHaveAttribute("aria-checked", "mixed");
    await expect(shown()).toEqual(["minus"]);
    await userEvent.click(box);
    await expect(box).toHaveAttribute("aria-checked", "true");
    await expect(shown()).toEqual(["check"]);
    await userEvent.click(box);
    await expect(box).toHaveAttribute("aria-checked", "false");
    await expect(shown()).toEqual([]);
  },
};
