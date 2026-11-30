import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, within } from "storybook/test";

import { navItems } from "../../stories/shell-fixtures";
import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { SideNav } from "./SideNav";

const COPY = { tr: { title: "Yan menü", nav: "Çalışma alanı menüsü" }, en: { title: "Side navigation", nav: "Workspace menu" } } as const;

const meta = {
  title: "Shell/SideNav",
  component: SideNav,
  args: { items: navItems("tr") },
} satisfies Meta<typeof SideNav>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const locale = storyLocale(globals);
    return (
      <MatrixPage title={COPY[locale].title}>
        <MatrixSection title={COPY[locale].nav}>
          <nav aria-label={COPY[locale].nav} className="w-full max-w-60 rounded-dr-lg border border-dr-border bg-dr-surface p-2">
            <SideNav items={navItems(locale)} />
          </nav>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const KeyboardOrderAndCurrentPage: Story = {
  tags: ["no-visual"],
  render: (args) => (
    <nav aria-label="Menü">
      <SideNav {...args} />
    </nav>
  ),
  play: async ({ canvasElement }) => {
    const links = within(canvasElement).getAllByRole("link");
    await expect(links).toHaveLength(12);
    await userEvent.tab();
    await expect(links[0]).toHaveFocus();
    await expect(parseFloat(getComputedStyle(links[0]!).outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.tab();
    await expect(links[1]).toHaveFocus();
    await expect(links[1]).toHaveAttribute("aria-current", "page");
    await expect(links.filter((l) => l.getAttribute("aria-current") === "page")).toHaveLength(1);
    for (const svg of canvasElement.querySelectorAll("svg")) await expect(svg).toHaveAttribute("aria-hidden", "true");
  },
};
