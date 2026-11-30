import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { Plus } from "lucide-react";
import { expect, fn, userEvent, waitFor, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Button } from "./Button";

const COPY = {
  tr: { title: "Düğme", intents: "Amaç", sizes: "Boyut", states: "Durum", primary: "Koleksiyon oluştur", secondary: "Taslağı kaydet", ghost: "Vazgeç", danger: "Kalıcı olarak sil", loading: "Kaydediliyor", disabled: "Gönderilemez", icon: "Gereksinim ekle" },
  en: { title: "Button", intents: "Intent", sizes: "Size", states: "State", primary: "Create collection", secondary: "Save draft", ghost: "Cancel", danger: "Delete permanently", loading: "Saving", disabled: "Cannot send", icon: "Add requirement" },
} as const;

const meta = {
  title: "Actions/Button",
  component: Button,
  args: { onClick: fn(), children: "Button" },
} satisfies Meta<typeof Button>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.intents}>
          <Button intent="primary">{t.primary}</Button>
          <Button intent="secondary">{t.secondary}</Button>
          <Button intent="ghost">{t.ghost}</Button>
          <Button intent="danger">{t.danger}</Button>
        </MatrixSection>
        <MatrixSection title={t.sizes}>
          <Button size="sm">{t.primary}</Button>
          <Button size="md">{t.primary}</Button>
          <Button size="lg">{t.primary}</Button>
          <Button size="md" intent="secondary" iconStart={<Plus aria-hidden="true" />}>
            {t.icon}
          </Button>
        </MatrixSection>
        <MatrixSection title={t.states}>
          <Button loading>{t.loading}</Button>
          <Button intent="secondary" loading>
            {t.loading}
          </Button>
          <Button disabled>{t.disabled}</Button>
          <Button intent="secondary" disabled>
            {t.disabled}
          </Button>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const Keyboard: Story = {
  tags: ["no-visual"],
  args: { children: "Kaydet" },
  play: async ({ args, canvasElement }) => {
    const button = within(canvasElement).getByRole("button", { name: "Kaydet" });
    await userEvent.tab();
    await expect(button).toHaveFocus();
    const style = getComputedStyle(button);
    await expect(style.outlineStyle).not.toBe("none");
    await expect(parseFloat(style.outlineWidth)).toBeGreaterThanOrEqual(2);
    await expect(parseFloat(style.outlineOffset)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard("{Enter}");
    await userEvent.keyboard(" ");
    await expect(args.onClick).toHaveBeenCalledTimes(2);
    await expect(button).toHaveAttribute("type", "button");
  },
};

export const LoadingKeepsLabelAndFocus: Story = {
  tags: ["no-visual"],
  args: { loading: true, children: "Kaydediliyor" },
  play: async ({ args, canvasElement }) => {
    const button = within(canvasElement).getByRole("button", { name: "Kaydediliyor" });
    await expect(button).toBeVisible();
    await expect(button).toHaveAttribute("aria-busy", "true");
    await expect(button).toHaveAttribute("aria-disabled", "true");
    await userEvent.tab();
    await expect(button).toHaveFocus();
    await userEvent.click(button);
    await userEvent.keyboard("{Enter}");
    await expect(args.onClick).not.toHaveBeenCalled();
  },
};

export const LoadingKeepsIntentColours: Story = {
  tags: ["no-visual"],
  render: () => (
    <div className="flex gap-2">
      <Button>Kaydet</Button>
      <Button loading>Kaydediliyor</Button>
      <Button disabled>Gönderilemez</Button>
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const bg = (name: string) => getComputedStyle(canvas.getByRole("button", { name })).backgroundColor;
    // A loading action is still the same action; only a disabled one switches to the disabled tokens.
    await expect(bg("Kaydediliyor")).toBe(bg("Kaydet"));
    await expect(bg("Gönderilemez")).not.toBe(bg("Kaydet"));
  },
};

export const DisabledIsSkipped: Story = {
  tags: ["no-visual"],
  args: { disabled: true, children: "Gönder" },
  play: async ({ args, canvasElement }) => {
    const button = within(canvasElement).getByRole("button", { name: "Gönder" });
    await expect(button).toBeDisabled();
    await userEvent.click(button);
    await expect(args.onClick).not.toHaveBeenCalled();
  },
};

export const AsChildLink: Story = {
  tags: ["no-visual"],
  render: () => (
    <Button asChild intent="secondary">
      <a href="#collections">Koleksiyonlar</a>
    </Button>
  ),
  play: async ({ canvasElement }) => {
    const link = within(canvasElement).getByRole("link", { name: "Koleksiyonlar" });
    await expect(link).toHaveAttribute("href", "#collections");
    await expect(link).not.toHaveAttribute("type");
  },
};

const slottedClick = fn();

export const AsChildKeepsClickAndKeyboard: Story = {
  tags: ["no-visual"],
  render: () => (
    <Button asChild intent="secondary" onClick={slottedClick}>
      <a href="#collections">Koleksiyonlar</a>
    </Button>
  ),
  play: async ({ canvasElement }) => {
    slottedClick.mockClear();
    // Keep the test page in place: hash navigation would reload the test iframe.
    const stay = (event: Event) => event.preventDefault();
    canvasElement.addEventListener("click", stay);
    const link = within(canvasElement).getByRole("link", { name: "Koleksiyonlar" });
    await userEvent.tab();
    await expect(link).toHaveFocus();
    await expect(parseFloat(getComputedStyle(link).outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard("{Enter}");
    await userEvent.click(link);
    await expect(slottedClick).toHaveBeenCalledTimes(2);
    canvasElement.removeEventListener("click", stay);
  },
};

const REASON = "Gönderim için en az bir alıcı gerekli.";
const unavailableClick = fn();

export const DisabledReasonIsFocusableAndExplained: Story = {
  tags: ["no-visual"],
  render: () => (
    <Button disabled disabledReason={REASON} onClick={unavailableClick}>
      Gönder
    </Button>
  ),
  play: async ({ canvasElement }) => {
    unavailableClick.mockClear();
    const button = within(canvasElement).getByRole("button", { name: "Gönder" });
    // Opt-in focusable mode: aria-disabled, not native disabled.
    await expect(button).not.toBeDisabled();
    await expect(button).toHaveAttribute("aria-disabled", "true");
    await expect(button).not.toHaveAttribute("aria-busy");
    await expect(button).toHaveAccessibleDescription(REASON);
    await userEvent.tab();
    await expect(button).toHaveFocus();
    await expect(parseFloat(getComputedStyle(button).outlineWidth)).toBeGreaterThanOrEqual(2);
    // The same explanation is visible to sighted keyboard and pointer users.
    await waitFor(() => expect(within(document.body).getByRole("tooltip")).toHaveTextContent(REASON));
    await userEvent.keyboard("{Enter}");
    await userEvent.keyboard(" ");
    await userEvent.click(button);
    await expect(unavailableClick).not.toHaveBeenCalled();
  },
};

const submitted = fn((event: { preventDefault: () => void }) => event.preventDefault());

export const DisabledReasonBlocksFormSubmission: Story = {
  tags: ["no-visual"],
  render: () => (
    <form onSubmit={submitted} aria-label="Talep">
      <label htmlFor="recipient">Alıcı</label>
      <input id="recipient" name="recipient" />
      <Button type="submit" disabled disabledReason={REASON}>
        Gönder
      </Button>
    </form>
  ),
  play: async ({ canvasElement }) => {
    submitted.mockClear();
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Gönder" }));
    // Implicit submission (Enter in a field) clicks the default button; it must not submit either.
    await userEvent.click(canvas.getByLabelText("Alıcı"));
    await userEvent.keyboard("ornek{Enter}");
    await expect(submitted).not.toHaveBeenCalled();
  },
};

export const PlainDisabledStaysNative: Story = {
  tags: ["no-visual"],
  render: () => <Button disabled>Gönder</Button>,
  play: async ({ canvasElement }) => {
    const button = within(canvasElement).getByRole("button", { name: "Gönder" });
    await expect(button).toBeDisabled();
    await expect(button).not.toHaveAttribute("aria-describedby");
  },
};
