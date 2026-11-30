import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, waitFor, within } from "storybook/test";

import { storyLocale, type StoryLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { Breadcrumb } from "../navigation/Breadcrumb";
import { EmptyState } from "../states/EmptyState";
import { AppShell } from "./AppShell";
import { PageHeader } from "./PageHeader";
import { navItems, SHELL_COPY } from "../../stories/shell-fixtures";
import { SideNav } from "./SideNav";

function BusinessExample({ locale }: { locale: StoryLocale }) {
  const t = SHELL_COPY[locale];
  return (
    <AppShell
      skipLinkLabel={t.skip}
      navigationLabel={t.nav}
      openNavigationLabel={t.open}
      closeNavigationLabel={t.close}
      collapseNavigationLabel={t.collapse}
      expandNavigationLabel={t.expand}
      brand={<span className="type-section">DocRelay</span>}
      navigationHeader={
        <div className="rounded-dr-md bg-dr-subtle px-3 py-2">
          <p className="type-label">{t.workspace}</p>
          <p className="type-caption text-dr-muted">{t.workspaceHint}</p>
        </div>
      }
      navigation={<SideNav items={navItems(locale)} />}
      headerContent={<span className="type-body text-dr-muted">{t.user}</span>}
    >
      <PageHeader
        breadcrumb={<Breadcrumb label={t.breadcrumb} items={[{ label: t.workspace, href: "#dashboard" }, { label: t.title }]} />}
        title={t.title}
        description={t.description}
        actions={<Button>{t.action}</Button>}
      />
      <EmptyState variant="first-use" title={t.empty} description={t.emptyBody} />
    </AppShell>
  );
}

const meta = {
  title: "Shell/AppShell",
  component: BusinessExample,
  args: { locale: "tr" },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof BusinessExample>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  render: (_args, { globals }) => <BusinessExample locale={storyLocale(globals)} />,
};

export const LandmarksAndCurrentPage: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getAllByRole("banner")).toHaveLength(1);
    await expect(canvas.getAllByRole("main")).toHaveLength(1);
    await expect(canvas.getByRole("main")).toHaveAttribute("id", "main-content");
    await expect(canvas.getAllByRole("heading", { level: 1 })).toHaveLength(1);
    // At most one navigation landmark with this name is exposed at any width (sidebar or drawer).
    await expect(canvas.queryAllByRole("navigation", { name: "Çalışma alanı menüsü" }).length).toBeLessThanOrEqual(1);
    const current = canvasElement.querySelectorAll('[aria-current="page"]');
    await expect([...current].map((a) => a.textContent)).toContain("Koleksiyonlar");
  },
};

export const SkipLinkIsFirstAndMovesToMain: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.tab();
    const skip = canvas.getByRole("link", { name: "Ana içeriğe geç" });
    await expect(skip).toHaveFocus();
    await userEvent.keyboard("{Enter}");
    await waitFor(() => expect(canvas.getByRole("main")).toHaveFocus());
  },
};
