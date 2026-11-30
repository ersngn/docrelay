import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, waitFor, within } from "storybook/test";

import { storyLocale } from "../../stories/support";
import { Link } from "../actions/Link";
import { SkipLink } from "./SkipLink";

const COPY = {
  tr: { skip: "Ana içeriğe geç", nav: "Ana menü", main: "Ana içerik", item: "Koleksiyonlar" },
  en: { skip: "Skip to main content", nav: "Main menu", main: "Main content", item: "Collections" },
} as const;

function Page({ skip, nav, main, item, focused = false }: { skip: string; nav: string; main: string; item: string; focused?: boolean }) {
  return (
    <div className="min-h-48 bg-dr-canvas text-dr-text">
      <SkipLink href="#main-content" data-force-visible={focused || undefined}>
        {skip}
      </SkipLink>
      <nav aria-label={nav} className="border-b border-dr-border p-4">
        <Link variant="standalone" href="#collections">
          {item}
        </Link>
      </nav>
      <main id="main-content" tabIndex={-1} className="p-4">
        <h1 className="type-page">{main}</h1>
      </main>
    </div>
  );
}

const meta = {
  title: "Navigation/SkipLink",
  component: Page,
  args: COPY.tr,
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Visual matrix shows the focused (visible) state; the link is hidden until focused. */
export const Matrix: Story = {
  render: (_args, { globals }) => <Page {...COPY[storyLocale(globals)]} focused />,
};

export const FirstTabStopMovesFocusToMain: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const skip = canvas.getByRole("link", { name: "Ana içeriğe geç" });
    await expect(skip.getBoundingClientRect().width).toBeLessThanOrEqual(1);
    await userEvent.tab();
    await expect(skip).toHaveFocus();
    const box = skip.getBoundingClientRect();
    await expect(box.width).toBeGreaterThan(1);
    await expect(box.height).toBeGreaterThanOrEqual(44);
    await expect(parseFloat(getComputedStyle(skip).outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard("{Enter}");
    await waitFor(() => expect(canvas.getByRole("main")).toHaveFocus());
  },
};

export const LiteralPercentInTargetStillMovesFocus: Story = {
  tags: ["no-visual"],
  render: () => (
    <div>
      <SkipLink href="#rapor-100%">Rapora geç</SkipLink>
      <section id="rapor-100%" tabIndex={-1} aria-label="Rapor" />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    canvas.getByRole("link", { name: "Rapora geç" }).focus();
    await userEvent.keyboard("{Enter}");
    await waitFor(() => expect(canvas.getByRole("region", { name: "Rapor" })).toHaveFocus());
  },
};
