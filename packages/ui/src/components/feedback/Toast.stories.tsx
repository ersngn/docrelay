import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { useState } from "react";
import { expect, userEvent, waitFor, within } from "storybook/test";

import { storyLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { Toast, ToastProvider, ToastViewport, TOAST_SUCCESS_DURATION_MS } from "./Toast";

const COPY = {
  tr: { provider: "Bildirim", viewport: "Bildirimler ({hotkey})", close: "Bildirimi kapat", saved: "Taslak kaydedildi", savedBody: "Değişiklikler bu çalışma alanında saklandı.", info: "Dışa aktarma hazırlanıyor", infoBody: "Hazır olduğunda indirme bağlantısı görünecek.", undo: "Geri al", show: "Kaydet" },
  en: { provider: "Notification", viewport: "Notifications ({hotkey})", close: "Dismiss notification", saved: "Draft saved", savedBody: "Your changes are stored in this workspace.", info: "Export is being prepared", infoBody: "A download link appears when it is ready.", undo: "Undo", show: "Save" },
} as const;

function Showcase({ t }: { t: (typeof COPY)["tr" | "en"] }) {
  return (
    <ToastProvider label={t.provider}>
      <div className="min-h-[24rem] bg-dr-canvas" />
      <Toast open tone="success" title={t.saved} description={t.savedBody} closeLabel={t.close} duration={Infinity} action={{ label: t.undo, altText: t.undo, onClick: () => {} }} />
      <Toast open tone="info" title={t.info} description={t.infoBody} closeLabel={t.close} duration={Infinity} />
      <ToastViewport label={t.viewport} />
    </ToastProvider>
  );
}

function Trigger({ t }: { t: (typeof COPY)["tr" | "en"] }) {
  const [open, setOpen] = useState(false);
  return (
    <ToastProvider label={t.provider}>
      <Button onClick={() => setOpen(true)}>{t.show}</Button>
      <Toast open={open} onOpenChange={setOpen} tone="success" title={t.saved} closeLabel={t.close} />
      <ToastViewport label={t.viewport} />
    </ToastProvider>
  );
}

const meta = {
  title: "Feedback/Toast",
  component: Trigger,
  args: { t: COPY.tr },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof Trigger>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  render: (_args, { globals }) => <Showcase t={COPY[storyLocale(globals)]} />,
};

export const AnnouncedAndDismissible: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const body = within(document.body);
    await userEvent.click(within(canvasElement).getByRole("button", { name: "Kaydet" }));
    const title = await body.findByText("Taslak kaydedildi", { selector: "[data-tone] *" });
    const toast = title.closest("[data-tone]");
    await expect(toast).toHaveAttribute("data-tone", "success");
    // Radix announces through its own live region, prefixed with the localized provider label.
    await waitFor(() => {
      const announced = body.getAllByRole("status").map((s) => s.textContent ?? "");
      expect(announced.some((text) => text.includes("Bildirim") && text.includes("Taslak kaydedildi"))).toBe(true);
    });
    // The viewport is a labelled region reachable with F8.
    await expect(body.getByRole("region", { name: /Bildirimler/ })).toBeInTheDocument();
    await userEvent.click(body.getByRole("button", { name: "Bildirimi kapat" }));
    await waitFor(() => expect(body.queryByText("Taslak kaydedildi")).toBeNull());
  },
};

export const SuccessDefaultsToFiveSeconds: Story = {
  tags: ["no-visual"],
  play: async () => {
    await expect(TOAST_SUCCESS_DURATION_MS).toBe(5000);
  },
};
