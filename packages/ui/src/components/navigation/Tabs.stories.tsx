import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, waitFor, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Tab, TabList, TabPanel, Tabs } from "./Tabs";

const COPY = {
  tr: {
    title: "Sekmeler", label: "Koleksiyon ayrıntıları", short: "Kısa liste", scroll: "Dar ekranda yatay kaydırma",
    tabs: [["overview", "Genel bakış"], ["requirements", "Gereksinimler"], ["activity", "Etkinlik geçmişi"], ["recipients", "Alıcılar"], ["settings", "Ayarlar"]],
    panel: "Seçili sekmenin içeriği burada görünür.",
  },
  en: {
    title: "Tabs", label: "Collection details", short: "Short list", scroll: "Horizontal scroll on narrow screens",
    tabs: [["overview", "Overview"], ["requirements", "Requirements"], ["activity", "Activity history"], ["recipients", "Recipients"], ["settings", "Settings"]],
    panel: "The selected tab's content appears here.",
  },
} as const;

function Example({ label, tabs, panel }: { label: string; tabs: readonly (readonly [string, string])[]; panel: string }) {
  return (
    <Tabs defaultValue={tabs[0]![0]} className="w-full">
      <TabList label={label}>
        {tabs.map(([value, text]) => (
          <Tab key={value} value={value}>
            {text}
          </Tab>
        ))}
      </TabList>
      {tabs.map(([value, text]) => (
        <TabPanel key={value} value={value}>
          <p className="type-body">
            {text}: {panel}
          </p>
        </TabPanel>
      ))}
    </Tabs>
  );
}

const meta = {
  title: "Navigation/Tabs",
  component: Example,
  args: { label: COPY.tr.label, tabs: COPY.tr.tabs, panel: COPY.tr.panel },
} satisfies Meta<typeof Example>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.short}>
          <Example label={t.label} tabs={t.tabs.slice(0, 2)} panel={t.panel} />
        </MatrixSection>
        <MatrixSection title={t.scroll}>
          <Example label={`${t.label} 2`} tabs={t.tabs} panel={t.panel} />
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const ArrowHomeEndAndPanelFocus: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const list = canvas.getByRole("tablist", { name: "Koleksiyon ayrıntıları" });
    await expect(list).toBeInTheDocument();
    const [first, second] = canvas.getAllByRole("tab");
    await userEvent.tab();
    await expect(first).toHaveFocus();
    await expect(first).toHaveAttribute("aria-selected", "true");
    await expect(parseFloat(getComputedStyle(first!).outlineWidth)).toBeGreaterThanOrEqual(2);
    await userEvent.keyboard("{ArrowRight}");
    await waitFor(() => expect(second).toHaveFocus());
    await expect(second).toHaveAttribute("aria-selected", "true");
    await expect(canvas.getByRole("tabpanel")).toHaveTextContent("Gereksinimler");
    await userEvent.keyboard("{End}");
    await waitFor(() => expect(canvas.getByRole("tab", { name: "Ayarlar" })).toHaveFocus());
    await userEvent.keyboard("{Home}");
    await waitFor(() => expect(first).toHaveFocus());
    await userEvent.tab();
    await expect(canvas.getByRole("tabpanel")).toHaveFocus();
  },
};

export const OnlyTheTabListScrolls: Story = {
  tags: ["no-visual"],
  render: (args) => (
    <div style={{ width: 280 }}>
      <Example {...args} />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const list = within(canvasElement).getByRole("tablist");
    await expect(list.scrollWidth).toBeGreaterThan(list.clientWidth);
    await expect(getComputedStyle(list).overflowX).toBe("auto");
    const last = within(canvasElement).getByRole("tab", { name: "Ayarlar" });
    last.focus();
    await waitFor(() => expect(last.getBoundingClientRect().right).toBeLessThanOrEqual(list.getBoundingClientRect().right + 1));
  },
};
