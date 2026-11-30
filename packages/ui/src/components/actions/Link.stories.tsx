import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Link } from "./Link";

const COPY = {
  tr: { title: "Bağlantı", inline: "Satır içi", standalone: "Bağımsız", sentence: "Ayrıntılar için", help: "yardım merkezine", rest: "göz atın.", all: "Tüm koleksiyonları görüntüle", external: "Durum sayfası", newTab: "(yeni sekmede açılır)" },
  en: { title: "Link", inline: "Inline", standalone: "Standalone", sentence: "For details, see the", help: "help centre", rest: "pages.", all: "View all collections", external: "Status page", newTab: "(opens in a new tab)" },
} as const;

const meta = {
  title: "Actions/Link",
  component: Link,
  args: { href: "#example", children: "Bağlantı" },
} satisfies Meta<typeof Link>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.inline}>
          <p className="type-body">
            {t.sentence} <Link href="#help">{t.help}</Link> {t.rest}
          </p>
        </MatrixSection>
        <MatrixSection title={t.standalone}>
          <Link variant="standalone" href="#collections">{t.all}</Link>
          <Link variant="standalone" href="https://status.example.invalid" external newTabLabel={t.newTab}>
            {t.external}
          </Link>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const KeyboardFocus: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const link = within(canvasElement).getByRole("link", { name: "Bağlantı" });
    await userEvent.tab();
    await expect(link).toHaveFocus();
    const s = getComputedStyle(link);
    await expect(s.outlineStyle).not.toBe("none");
    await expect(parseFloat(s.outlineWidth)).toBeGreaterThanOrEqual(2);
    // Links are identified by underline, not colour alone.
    await expect(s.textDecorationLine).toContain("underline");
  },
};

export const ExternalOpensSafely: Story = {
  tags: ["no-visual"],
  args: { href: "https://status.example.invalid", external: true, newTabLabel: "(yeni sekmede açılır)", children: "Durum sayfası" },
  play: async ({ canvasElement }) => {
    const link = within(canvasElement).getByRole("link", { name: "Durum sayfası (yeni sekmede açılır)" });
    await expect(link).toHaveAttribute("target", "_blank");
    await expect(link).toHaveAttribute("rel", "noopener noreferrer");
  },
};

export const CallerRelCannotDropNoopener: Story = {
  tags: ["no-visual"],
  render: () => (
    <div>
      <Link href="https://a.example.invalid" external newTabLabel="(yeni sekme)" rel="nofollow">
        Harici
      </Link>
      <Link href="https://b.example.invalid" target="_blank">
        Hedefli
      </Link>
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    for (const name of [/Harici/, /Hedefli/]) {
      const rel = canvas.getByRole("link", { name }).getAttribute("rel") ?? "";
      await expect(rel.split(" ")).toEqual(expect.arrayContaining(["noopener", "noreferrer"]));
    }
    await expect(canvas.getByRole("link", { name: /Harici/ }).getAttribute("rel")).toContain("nofollow");
    await expect(canvas.getByRole("link", { name: /Harici/ })).toHaveAttribute("target", "_blank");
  },
};

export const AsChildChildTargetBlankKeepsSafety: Story = {
  tags: ["no-visual"],
  render: () => (
    <Link asChild>
      <a href="https://c.example.invalid" target="_blank" rel="nofollow">
        Dış
      </a>
    </Link>
  ),
  play: async ({ canvasElement }) => {
    const link = within(canvasElement).getByRole("link", { name: "Dış" });
    await expect(link).toHaveAttribute("target", "_blank");
    await expect((link.getAttribute("rel") ?? "").split(" ").sort()).toEqual(["nofollow", "noopener", "noreferrer"]);
  },
};
