import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { useState } from "react";
import { expect, userEvent, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { LoadingState } from "./LoadingState";
import { Skeleton } from "./Skeleton";

const COPY = {
  tr: { title: "Yükleniyor durumu", spinner: "Gösterge", skeleton: "İskelet", label: "Koleksiyonlar yükleniyor" },
  en: { title: "Loading state", spinner: "Indicator", skeleton: "Skeleton", label: "Loading collections" },
} as const;

const meta = {
  title: "States/LoadingState",
  component: LoadingState,
  args: { label: COPY.tr.label },
} satisfies Meta<typeof LoadingState>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.spinner}>
          <LoadingState label={t.label} className="w-full" />
        </MatrixSection>
        <MatrixSection title={t.skeleton}>
          <LoadingState label={t.label} className="w-full max-w-md">
            <div className="flex flex-col gap-2">
              <Skeleton className="h-10 w-full" />
              <Skeleton className="h-10 w-full" />
              <Skeleton className="h-10 w-full" />
            </div>
          </LoadingState>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

/** No live region may be busy or sit inside a busy ancestor (AT may hold back its announcement). */
const statusIsAnnounceable = (status: HTMLElement) => !status.closest('[aria-busy="true"]');

export const StatusIsNotBusy: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const statuses = canvas.getAllByRole("status");
    await expect(statuses).toHaveLength(1);
    await expect(statuses[0]).toHaveTextContent("Koleksiyonlar yükleniyor");
    await expect(statuses[0]).not.toHaveAttribute("aria-busy");
    await expect(statusIsAnnounceable(statuses[0]!)).toBe(true);
    await expect(canvas.getByText("Koleksiyonlar yükleniyor")).toBeVisible();
    await expect(canvasElement.querySelectorAll("[aria-live]")).toHaveLength(0);
  },
};

export const SkeletonRegionIsBusyStatusIsNot: Story = {
  tags: ["no-visual"],
  render: (args) => (
    <LoadingState {...args}>
      <Skeleton className="h-10 w-64" />
    </LoadingState>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const statuses = canvas.getAllByRole("status");
    await expect(statuses).toHaveLength(1);
    await expect(statuses[0]).toHaveTextContent("Koleksiyonlar yükleniyor");
    await expect(statusIsAnnounceable(statuses[0]!)).toBe(true);
    const busy = canvasElement.querySelector('[aria-busy="true"]');
    await expect(busy).not.toBeNull();
    await expect(busy!.querySelector("[data-skeleton]")).not.toBeNull();
    await expect(busy!.contains(statuses[0]!)).toBe(false);
  },
};

/**
 * Documented consumer pattern: the region that receives the data carries aria-busy while loading, and
 * LoadingState is rendered next to it (never inside it), then removed when the data arrives.
 */
function ConsumerPattern() {
  const [loading, setLoading] = useState(true);
  return (
    <div>
      <button type="button" onClick={() => setLoading(false)}>
        Yüklemeyi bitir
      </button>
      {loading && <LoadingState label="Koleksiyonlar yükleniyor" />}
      <ul aria-label="Koleksiyonlar" aria-busy={loading}>
        {!loading && <li>Tedarikçi kayıt belgeleri</li>}
      </ul>
    </div>
  );
}

export const ConsumerRegionTransition: Story = {
  tags: ["no-visual"],
  render: () => <ConsumerPattern />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const list = canvas.getByRole("list", { name: "Koleksiyonlar" });
    await expect(list).toHaveAttribute("aria-busy", "true");
    await expect(statusIsAnnounceable(canvas.getByRole("status"))).toBe(true);
    await userEvent.click(canvas.getByRole("button", { name: "Yüklemeyi bitir" }));
    await expect(list).toHaveAttribute("aria-busy", "false");
    await expect(canvas.queryByRole("status")).toBeNull();
    await expect(within(list).getByText("Tedarikçi kayıt belgeleri")).toBeVisible();
  },
};
