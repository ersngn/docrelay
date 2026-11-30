import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Skeleton } from "./Skeleton";

const COPY = { tr: { title: "İskelet", shapes: "Şekil" }, en: { title: "Skeleton", shapes: "Shape" } } as const;

const meta = {
  title: "States/Skeleton",
  component: Skeleton,
  args: { className: "h-4 w-40" },
} satisfies Meta<typeof Skeleton>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.shapes}>
          <div className="flex w-full max-w-md items-start gap-3">
            <Skeleton shape="circle" className="size-10" />
            <div className="flex flex-1 flex-col gap-2">
              <Skeleton className="h-5 w-3/4" />
              <Skeleton className="h-4 w-full" />
              <Skeleton className="h-4 w-1/2" />
            </div>
          </div>
          <Skeleton shape="block" className="h-24 w-full max-w-md" />
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const HiddenAndMotionSafe: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const el = canvasElement.querySelector("[data-skeleton]");
    await expect(el).toHaveAttribute("aria-hidden", "true");
    await expect(el?.getAttribute("class") ?? "").toContain("motion-reduce:animate-none");
    // Keeps the size it was given (layout does not jump when content arrives).
    await expect(Math.round(el!.getBoundingClientRect().width)).toBe(160);
  },
};
