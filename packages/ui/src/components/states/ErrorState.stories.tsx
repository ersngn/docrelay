import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, fn, userEvent, within } from "storybook/test";

import { MatrixPage, storyLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { ErrorState } from "./ErrorState";

const COPY = {
  tr: {
    title: "Hata durumu",
    error: ["Koleksiyonlar yüklenemedi", "Geçici bir sorun oluştu. Birkaç saniye sonra yeniden deneyin.", "Yeniden dene"],
    offline: ["İnternet bağlantısı yok", "Bağlantı geri geldiğinde sayfayı yenileyin.", "Yenile"],
  },
  en: {
    title: "Error state",
    error: ["Collections could not be loaded", "A temporary problem occurred. Try again in a few seconds.", "Try again"],
    offline: ["No internet connection", "Refresh the page when you are back online.", "Refresh"],
  },
} as const;

const meta = {
  title: "States/ErrorState",
  component: ErrorState,
  args: { variant: "error", title: COPY.tr.error[0], description: COPY.tr.error[1] },
} satisfies Meta<typeof ErrorState>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <ErrorState variant="error" title={t.error[0]} description={t.error[1]} action={<Button intent="secondary">{t.error[2]}</Button>} />
        <ErrorState variant="offline" title={t.offline[0]} description={t.offline[1]} action={<Button intent="secondary">{t.offline[2]}</Button>} />
      </MatrixPage>
    );
  },
};

const retry = fn();

export const RetryIsKeyboardReachable: Story = {
  tags: ["no-visual"],
  render: (args) => <ErrorState {...args} action={<Button onClick={retry}>Yeniden dene</Button>} />,
  play: async ({ canvasElement }) => {
    retry.mockClear();
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("heading", { name: "Koleksiyonlar yüklenemedi" })).toBeInTheDocument();
    await userEvent.tab();
    await expect(canvas.getByRole("button", { name: "Yeniden dene" })).toHaveFocus();
    await userEvent.keyboard("{Enter}");
    await expect(retry).toHaveBeenCalledTimes(1);
  },
};

export const LiveWhenItReplacesContent: Story = {
  tags: ["no-visual"],
  args: { live: true },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByRole("alert")).toHaveTextContent("Koleksiyonlar yüklenemedi");
  },
};
