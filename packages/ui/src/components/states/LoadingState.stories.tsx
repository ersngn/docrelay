import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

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

export const BusyStatusWithVisibleLabel: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const status = within(canvasElement).getByRole("status");
    await expect(status).toHaveAttribute("aria-busy", "true");
    await expect(status).toHaveTextContent("Koleksiyonlar yükleniyor");
    await expect(within(canvasElement).getByText("Koleksiyonlar yükleniyor")).toBeVisible();
  },
};

export const SkeletonKeepsAnAccessibleLabel: Story = {
  tags: ["no-visual"],
  render: (args) => (
    <LoadingState {...args}>
      <Skeleton className="h-10 w-64" />
    </LoadingState>
  ),
  play: async ({ canvasElement }) => {
    const status = within(canvasElement).getByRole("status");
    await expect(status).toHaveTextContent("Koleksiyonlar yükleniyor");
    await expect(status).toHaveAttribute("aria-busy", "true");
  },
};
