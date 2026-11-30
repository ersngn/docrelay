import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, within } from "storybook/test";

import { cn } from "../lib/cn";

/*
 * Tooling smoke story (F05 tooling preflight): proves Storybook renders the approved tokens,
 * Inter, light/dark themes, TR/EN text and visible keyboard focus. It is NOT a product component;
 * F05-T01 adds the real primitives.
 */

const SEMANTIC = [
  ["canvas", "bg-dr-canvas"],
  ["surface", "bg-dr-surface"],
  ["subtle", "bg-dr-subtle"],
  ["primary", "bg-dr-primary"],
  ["success", "bg-dr-success"],
  ["warning", "bg-dr-warning"],
  ["error", "bg-dr-error"],
  ["info", "bg-dr-info"],
] as const;

const COPY = {
  tr: { title: "Tasarım temelleri", body: "Onaylı DocRelay belirteçleri", action: "Odak örneği" },
  en: { title: "Design foundations", body: "Approved DocRelay tokens", action: "Focus sample" },
} as const;

function FoundationsPreview({ locale }: { locale: "tr" | "en" }) {
  const t = COPY[locale];
  return (
    <main className="bg-dr-canvas text-dr-text font-sans p-4">
      <h1 className="text-2xl font-semibold">{t.title}</h1>
      <p className="text-dr-muted mt-1">{t.body}</p>
      <ul className="mt-4 grid grid-cols-2 gap-2 tablet:grid-cols-4" aria-label={t.body}>
        {SEMANTIC.map(([name, bg]) => (
          <li key={name} className="rounded-dr-md border border-dr-border bg-dr-surface p-2">
            <span aria-hidden="true" className={cn("block h-8 rounded-dr-sm border border-dr-border", bg)} />
            <span className="mt-1 block text-sm">{name}</span>
          </li>
        ))}
      </ul>
      <button
        type="button"
        className="mt-4 min-h-11 rounded-dr-md bg-dr-primary px-4 text-dr-on-primary hover:bg-dr-primary-hover focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus"
      >
        {t.action}
      </button>
    </main>
  );
}

const meta = {
  title: "Foundations/Tokens",
  component: FoundationsPreview,
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => <FoundationsPreview locale={(globals.locale ?? "tr") as "tr" | "en"} />,
  args: { locale: "tr" },
} satisfies Meta<typeof FoundationsPreview>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};

export const KeyboardFocus: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.tab();
    const button = canvas.getByRole("button");
    await expect(button).toHaveFocus();
    await expect(getComputedStyle(button).outlineStyle).not.toBe("none");
  },
};
