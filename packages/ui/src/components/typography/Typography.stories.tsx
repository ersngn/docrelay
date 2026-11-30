import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { storyLocale } from "../../stories/support";
import { Heading, Text } from "./Typography";

const COPY = {
  tr: {
    display: "Belgeleri toplayın",
    page: "Koleksiyonlar",
    section: "İnceleme bekleyenler",
    bodyLg: "Gerekli belgeleri tek bir güvenli çalışma alanında isteyin, inceleyin ve tamamlayın.",
    body: "Alıcı, son tarihten önce eksik belgeleri yükleyebilir. Şişli, Çağlayan, Iğdır ve Ödemiş gibi uzun Türkçe etiketler satır sarar.",
    caption: "Son güncelleme 30.11.2026",
    label: "E-posta adresi",
  },
  en: {
    display: "Collect documents",
    page: "Collections",
    section: "Awaiting review",
    bodyLg: "Request, review and complete required documents in one secure workspace.",
    body: "The recipient can upload missing documents before the due date. Long labels wrap instead of overflowing.",
    caption: "Last updated 30 Nov 2026",
    label: "Email address",
  },
} as const;

const meta = {
  title: "Foundations/Typography",
  component: Text,
  args: { children: "Metin" },
} satisfies Meta<typeof Text>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <main className="flex flex-col gap-4 bg-dr-canvas p-4 text-dr-text tablet:p-6">
        <Heading level={1} variant="display">{t.display}</Heading>
        <Heading level={2} variant="page">{t.page}</Heading>
        <Heading level={3} variant="section">{t.section}</Heading>
        <Text variant="body-lg">{t.bodyLg}</Text>
        <Text>{t.body}</Text>
        <Text variant="caption" tone="muted">{t.caption}</Text>
        <Text as="span" variant="label">{t.label}</Text>
      </main>
    );
  },
};

const expected = {
  display: ["32px", "40px", "700"],
  page: ["28px", "36px", "600"],
  section: ["20px", "28px", "600"],
  "body-lg": ["16px", "24px", "400"],
  body: ["14px", "20px", "400"],
  caption: ["12px", "16px", "400"],
  label: ["14px", "20px", "500"],
} as const;

export const ApprovedScale: Story = {
  tags: ["no-visual"],
  render: () => (
    <div>
      <Heading level={1} variant="display">display</Heading>
      <Heading level={2} variant="page">page</Heading>
      <Heading level={3} variant="section">section</Heading>
      <Text variant="body-lg">body-lg</Text>
      <Text variant="body">body</Text>
      <Text variant="caption">caption</Text>
      <Text variant="label">label</Text>
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    for (const [name, [size, lineHeight, weight]] of Object.entries(expected)) {
      const el = canvas.getByText(name);
      const s = getComputedStyle(el);
      await expect([name, s.fontSize, s.lineHeight, s.fontWeight]).toEqual([name, size, lineHeight, weight]);
      await expect(s.fontFamily).toContain("Inter");
    }
    // Headings keep document semantics independent of the visual style.
    await expect(canvas.getByRole("heading", { level: 2, name: "page" })).toBeInTheDocument();
  },
};

export const InterIsServedForTheTokenFamily: Story = {
  tags: ["no-visual"],
  render: () => <Text>Inter ğüşıöç İĞÜŞÖÇ</Text>,
  play: async () => {
    // --dr-font is "Inter, system-ui, sans-serif": a web font must be registered under the family
    // name "Inter" (Latin + Latin Extended for Turkish), otherwise every render silently falls back.
    for (const weight of [400, 500, 600, 700]) {
      const faces = await document.fonts.load(`${weight} 14px Inter`, "ğüşıİ");
      await expect(faces.length, `Inter ${weight}`).toBeGreaterThan(0);
    }
  },
};

export const RemUnitsScaleWithTextZoom: Story = {
  tags: ["no-visual"],
  render: () => <Text>zoom</Text>,
  play: async ({ canvasElement }) => {
    const html = document.documentElement;
    const before = html.style.fontSize;
    html.style.fontSize = "200%";
    try {
      await expect(getComputedStyle(within(canvasElement).getByText("zoom")).fontSize).toBe("28px");
    } finally {
      html.style.fontSize = before;
    }
  },
};
