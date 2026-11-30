import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { MatrixPage, storyLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { EmptyState } from "./EmptyState";

const COPY = {
  tr: {
    title: "Boş durum",
    firstUse: ["Henüz koleksiyon yok", "İlk belge talebinizi oluşturarak başlayın.", "Koleksiyon oluştur"],
    noResults: ["Sonuç bulunamadı", "Filtreleri değiştirin veya temizleyin.", "Filtreleri temizle"],
    noAccess: ["Bu alana erişiminiz yok", "Erişim gerekiyorsa çalışma alanı yöneticinize başvurun."],
  },
  en: {
    title: "Empty state",
    firstUse: ["No collections yet", "Start by creating your first document request.", "Create collection"],
    noResults: ["No results found", "Change or clear the filters.", "Clear filters"],
    noAccess: ["You don't have access to this area", "Ask your workspace administrator if you need access."],
  },
} as const;

const meta = {
  title: "States/EmptyState",
  component: EmptyState,
  args: { variant: "first-use", title: COPY.tr.firstUse[0], description: COPY.tr.firstUse[1] },
} satisfies Meta<typeof EmptyState>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <EmptyState variant="first-use" title={t.firstUse[0]} description={t.firstUse[1]} action={<Button>{t.firstUse[2]}</Button>} />
        <EmptyState variant="no-results" title={t.noResults[0]} description={t.noResults[1]} action={<Button intent="secondary">{t.noResults[2]}</Button>} />
        <EmptyState variant="no-access" title={t.noAccess[0]} description={t.noAccess[1]} />
      </MatrixPage>
    );
  },
};

export const DistinctVariantsAndHeading: Story = {
  tags: ["no-visual"],
  render: () => (
    <div>
      <EmptyState variant="first-use" title="İlk" headingLevel={3} />
      <EmptyState variant="no-results" title="Sonuç yok" headingLevel={3} />
      <EmptyState variant="no-access" title="Erişim yok" headingLevel={3} />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getAllByRole("heading", { level: 3 })).toHaveLength(3);
    const variants = [...canvasElement.querySelectorAll("[data-variant]")].map((el) => el.getAttribute("data-variant"));
    await expect(variants).toEqual(["first-use", "no-results", "no-access"]);
    const icons = [...canvasElement.querySelectorAll("svg")].map((svg) => svg.getAttribute("class"));
    await expect(new Set(icons).size).toBe(3);
    for (const svg of canvasElement.querySelectorAll("svg")) await expect(svg).toHaveAttribute("aria-hidden", "true");
  },
};
