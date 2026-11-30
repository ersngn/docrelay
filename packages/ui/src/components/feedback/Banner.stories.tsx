import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, fn, userEvent, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { Banner } from "./Banner";

const COPY = {
  tr: {
    title: "Bant", tones: "Ton",
    info: ["Bakım planlandı", "Belge yükleme 2 Aralık 02.00–03.00 arasında kısa süreli yavaşlayabilir."],
    success: ["Toplu talep gönderildi", "12 alıcıdan 12'sine davet oluşturuldu."],
    warning: ["Kota sınırına yaklaşıyorsunuz", "Bu ay etkin koleksiyon sınırınızın %90'ını kullandınız."],
    error: ["Değişiklikler kaydedilemedi", "Bağlantınızı kontrol edip yeniden deneyin. Girdiğiniz bilgiler bu sayfada korunuyor."],
    retry: "Yeniden dene", dismiss: "Bandı kapat",
  },
  en: {
    title: "Banner", tones: "Tone",
    info: ["Maintenance scheduled", "Uploads may be briefly slower on 2 December, 02:00–03:00."],
    success: ["Batch request sent", "Invitations were created for 12 of 12 recipients."],
    warning: ["You are close to your quota", "You have used 90% of this month's active collection limit."],
    error: ["Changes could not be saved", "Check your connection and try again. What you entered is kept on this page."],
    retry: "Try again", dismiss: "Dismiss banner",
  },
} as const;

const meta = {
  title: "Feedback/Banner",
  component: Banner,
  args: { tone: "info", title: COPY.tr.info[0], children: COPY.tr.info[1] },
} satisfies Meta<typeof Banner>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.tones}>
          <div className="grid w-full gap-3">
            <Banner tone="info" title={t.info[0]} dismissLabel={t.dismiss} onDismiss={() => {}}>{t.info[1]}</Banner>
            <Banner tone="success" title={t.success[0]}>{t.success[1]}</Banner>
            <Banner tone="warning" title={t.warning[0]}>{t.warning[1]}</Banner>
            <Banner tone="error" title={t.error[0]} action={<Button size="sm" intent="secondary">{t.retry}</Button>}>{t.error[1]}</Banner>
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const ErrorIsAnAlertOthersAreStatus: Story = {
  tags: ["no-visual"],
  render: () => (
    <div>
      <Banner tone="error" title="Kaydedilemedi">Yeniden deneyin.</Banner>
      <Banner tone="info" title="Bakım">Kısa yavaşlama.</Banner>
    </div>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("alert")).toHaveTextContent("Kaydedilemedi");
    await expect(canvas.getByRole("status")).toHaveTextContent("Bakım");
    for (const svg of canvasElement.querySelectorAll("svg")) await expect(svg).toHaveAttribute("aria-hidden", "true");
  },
};

export const DismissWithKeyboard: Story = {
  tags: ["no-visual"],
  args: { dismissLabel: "Bandı kapat", onDismiss: fn() },
  play: async ({ args, canvasElement }) => {
    const button = within(canvasElement).getByRole("button", { name: "Bandı kapat" });
    await userEvent.tab();
    await expect(button).toHaveFocus();
    await userEvent.keyboard("{Enter}");
    await expect(args.onDismiss).toHaveBeenCalledTimes(1);
  },
};
