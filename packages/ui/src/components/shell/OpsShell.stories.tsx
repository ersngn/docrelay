import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { storyLocale, type StoryLocale } from "../../stories/support";
import { EmptyState } from "../states/EmptyState";
import { OpsShell } from "./OpsShell";
import { PageHeader } from "./PageHeader";
import { OPS_NAV, SHELL_COPY } from "../../stories/shell-fixtures";
import { SideNav } from "./SideNav";

const COPY = {
  tr: { marker: "Platform operasyonları", nav: "Operasyon menüsü", title: "Operasyon özeti", description: "Yalnız toplu meta veriler; müşteri dosyası içeriği gösterilmez.", empty: "Henüz gösterilecek metrik yok", emptyBody: "Operasyon panoları sonraki adımlarda eklenecek." },
  en: { marker: "Platform operations", nav: "Operations menu", title: "Operations overview", description: "Aggregate metadata only; no customer file content is shown.", empty: "No metrics to show yet", emptyBody: "Operations dashboards are added in later steps." },
} as const;

function Example({ locale }: { locale: StoryLocale }) {
  const s = SHELL_COPY[locale];
  const t = COPY[locale];
  return (
    <OpsShell
      markerLabel={t.marker}
      skipLinkLabel={s.skip}
      navigationLabel={t.nav}
      openNavigationLabel={s.open}
      closeNavigationLabel={s.close}
      collapseNavigationLabel={s.collapse}
      expandNavigationLabel={s.expand}
      brand={<span className="type-section">DocRelay</span>}
      navigation={<SideNav items={OPS_NAV[locale].map(([key, label, icon]) => ({ key, label, icon, href: `#${key}`, current: key === "dashboard" }))} />}
    >
      <PageHeader title={t.title} description={t.description} />
      <EmptyState variant="no-results" title={t.empty} description={t.emptyBody} />
    </OpsShell>
  );
}

const meta = {
  title: "Shell/OpsShell",
  component: Example,
  args: { locale: "tr" },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof Example>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  render: (_args, { globals }) => <Example locale={storyLocale(globals)} />,
};

export const DistinctOpsMarkerAndNoTenantNavigation: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const banner = canvas.getByRole("banner");
    await expect(within(banner).getByText("Platform operasyonları")).toBeVisible();
    await expect(banner).toHaveAttribute("data-shell", "ops");
    const links = [...canvasElement.querySelectorAll("a[href]")].map((a) => a.getAttribute("href"));
    await expect(links.some((h) => /collections|reviews|documents|recipient/.test(h ?? ""))).toBe(false);
  },
};
