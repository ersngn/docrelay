import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Breadcrumb } from "./Breadcrumb";

const COPY = {
  tr: { title: "İçerik yolu", label: "İçerik yolu", items: ["Çalışma alanı", "Koleksiyonlar", "Tedarikçi kayıt belgeleri — 2026 yıllık yenileme"] },
  en: { title: "Breadcrumb", label: "Breadcrumb", items: ["Workspace", "Collections", "Supplier onboarding documents — 2026 annual renewal"] },
} as const;

const toItems = (labels: readonly string[]) => labels.map((label, i) => (i < labels.length - 1 ? { label, href: `#level-${i}` } : { label }));

const meta = {
  title: "Navigation/Breadcrumb",
  component: Breadcrumb,
  args: { label: COPY.tr.label, items: toItems(COPY.tr.items) },
} satisfies Meta<typeof Breadcrumb>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.title}>
          <Breadcrumb label={t.label} items={toItems(t.items)} />
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const LandmarkAndCurrentPage: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const nav = canvas.getByRole("navigation", { name: "İçerik yolu" });
    const items = within(nav).getAllByRole("listitem");
    await expect(items).toHaveLength(3);
    await expect(within(nav).getAllByRole("link")).toHaveLength(2);
    const current = within(nav).getByText(COPY.tr.items[2]);
    await expect(current).toHaveAttribute("aria-current", "page");
    await expect(current.tagName).not.toBe("A");
    // Separators are decorative.
    for (const svg of nav.querySelectorAll("svg")) await expect(svg).toHaveAttribute("aria-hidden", "true");
  },
};
