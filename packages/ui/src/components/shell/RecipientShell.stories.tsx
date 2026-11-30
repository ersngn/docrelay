import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { storyLocale, type StoryLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { Badge } from "../status/Badge";
import { RecipientShell } from "./RecipientShell";

const COPY = {
  tr: { skip: "Ana içeriğe geç", org: "Örnek Danışmanlık", product: "DocRelay güvenli belge talebi", title: "Talep özeti", body: "Bu talepte 5 öğeden 3'ü kabul edildi.", cta: "Devam et", footer: "Belgeleriniz yalnızca bu talebi gönderen kuruma iletilir.", lang: "Dil: Türkçe", due: "Son tarih 12.12.2026" },
  en: { skip: "Skip to main content", org: "Example Consulting", product: "DocRelay secure document request", title: "Request summary", body: "3 of 5 items in this request have been accepted.", cta: "Continue", footer: "Your documents are only shared with the organisation that sent this request.", lang: "Language: English", due: "Due 12 Dec 2026" },
} as const;

function Example({ locale, authorized = true }: { locale: StoryLocale; authorized?: boolean }) {
  const t = COPY[locale];
  return (
    <RecipientShell
      skipLinkLabel={t.skip}
      productLabel={t.product}
      organizationName={authorized ? t.org : undefined}
      headerContent={<span className="type-caption text-dr-muted">{t.lang}</span>}
      footer={t.footer}
      stickyAction={authorized ? <Button className="w-full">{t.cta}</Button> : undefined}
    >
      <h1 className="type-page">{t.title}</h1>
      {authorized && (
        <>
          <p className="mt-2 type-body text-dr-muted">{t.body}</p>
          <div className="mt-3">
            <Badge tone="warning">{t.due}</Badge>
          </div>
        </>
      )}
    </RecipientShell>
  );
}

const meta = {
  title: "Shell/RecipientShell",
  component: Example,
  args: { locale: "tr" },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof Example>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  render: (_args, { globals }) => <Example locale={storyLocale(globals)} />,
};

export const BeforeAuthorizationShowsNoOrganization: Story = {
  tags: ["no-visual"],
  args: { authorized: false },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.queryByText(COPY.tr.org)).toBeNull();
    await expect(canvas.getByText(COPY.tr.product)).toBeVisible();
    await expect(canvas.getAllByRole("main")).toHaveLength(1);
    await expect(canvas.getAllByRole("banner")).toHaveLength(1);
    // The recipient shell has no business or ops navigation.
    await expect(canvas.queryAllByRole("navigation")).toHaveLength(0);
  },
};

export const ContentIsMobileWidthAndStickyActionReserved: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const main = within(canvasElement).getByRole("main");
    await expect(main.querySelector("[data-recipient-content]")!.getBoundingClientRect().width).toBeLessThanOrEqual(640);
    await expect(within(canvasElement).getByText(COPY.tr.org)).toBeVisible();
    await expect(canvasElement.querySelector("[data-sticky-action]")).not.toBeNull();
  },
};
