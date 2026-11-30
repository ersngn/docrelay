import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { Breadcrumb } from "../navigation/Breadcrumb";
import { PageHeader } from "./PageHeader";

const COPY = {
  tr: { title: "Sayfa başlığı", section: "Durum", page: "Tedarikçi kayıt belgeleri — 2026 yıllık yenileme", description: "Alıcının yüklediği belgeler inceleme bekliyor.", crumb: "İçerik yolu", ws: "Çalışma alanı", list: "Koleksiyonlar", primary: "Hatırlatma gönder", secondary: "Düzenle" },
  en: { title: "Page header", section: "State", page: "Supplier onboarding documents — 2026 annual renewal", description: "Documents uploaded by the recipient are awaiting review.", crumb: "Breadcrumb", ws: "Workspace", list: "Collections", primary: "Send reminder", secondary: "Edit" },
} as const;

const meta = {
  title: "Shell/PageHeader",
  component: PageHeader,
  args: { title: COPY.tr.page },
} satisfies Meta<typeof PageHeader>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.section}>
          <div className="w-full">
            <PageHeader
              breadcrumb={<Breadcrumb label={t.crumb} items={[{ label: t.ws, href: "#ws" }, { label: t.list, href: "#list" }, { label: t.page }]} />}
              title={t.page}
              description={t.description}
              actions={
                <>
                  <Button intent="secondary">{t.secondary}</Button>
                  <Button>{t.primary}</Button>
                </>
              }
            />
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const SingleH1WithDescription: Story = {
  tags: ["no-visual"],
  args: { description: "Açıklama metni" },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const h1 = canvas.getByRole("heading", { level: 1 });
    await expect(h1).toHaveTextContent(COPY.tr.page);
    await expect(canvas.getByText("Açıklama metni")).toBeVisible();
  },
};
