import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { Info } from "lucide-react";
import { expect, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Badge } from "./Badge";

const COPY = {
  tr: { title: "Rozet", tones: "Ton", neutral: "Taslak sürüm", info: "Yeni", success: "Doğrulandı", warning: "Süresi yaklaşıyor", error: "Eksik bilgi", icon: "Bilgi", long: "Çok uzun bir rozet metni dar ekranlarda satır sarar" },
  en: { title: "Badge", tones: "Tone", neutral: "Draft version", info: "New", success: "Confirmed", warning: "Due soon", error: "Missing information", icon: "Info", long: "A very long badge text wraps on narrow screens" },
} as const;

const meta = {
  title: "Status/Badge",
  component: Badge,
  args: { tone: "neutral", children: "Taslak sürüm" },
} satisfies Meta<typeof Badge>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.tones}>
          <Badge tone="neutral">{t.neutral}</Badge>
          <Badge tone="info">{t.info}</Badge>
          <Badge tone="success">{t.success}</Badge>
          <Badge tone="warning">{t.warning}</Badge>
          <Badge tone="error">{t.error}</Badge>
          <Badge tone="info" icon={<Info />}>{t.icon}</Badge>
          <Badge tone="neutral">{t.long}</Badge>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const TextIsTheAccessibleContent: Story = {
  tags: ["no-visual"],
  args: { tone: "info", icon: <Info />, children: "Yeni" },
  play: async ({ canvasElement }) => {
    const badge = within(canvasElement).getByText("Yeni").closest("[data-tone]");
    await expect(badge).toHaveAttribute("data-tone", "info");
    await expect(badge?.querySelector("svg")).toHaveAttribute("aria-hidden", "true");
  },
};
