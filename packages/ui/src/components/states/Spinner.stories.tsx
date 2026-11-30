import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { Spinner } from "./Spinner";

const COPY = {
  tr: { title: "Yükleniyor göstergesi", sizes: "Boyut", label: "Yükleniyor" },
  en: { title: "Spinner", sizes: "Size", label: "Loading" },
} as const;

const meta = {
  title: "States/Spinner",
  component: Spinner,
  args: { label: "Yükleniyor" },
} satisfies Meta<typeof Spinner>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.sizes}>
          <Spinner size="sm" label={t.label} />
          <Spinner size="md" label={t.label} />
          <Spinner size="lg" label={t.label} />
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const AnnouncesStatus: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const status = within(canvasElement).getByRole("status");
    await expect(status).toHaveTextContent("Yükleniyor");
    await expect(status.querySelector("svg")).toHaveAttribute("aria-hidden", "true");
  },
};

export const DecorativeIsHidden: Story = {
  tags: ["no-visual"],
  args: { label: undefined, decorative: true },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).queryByRole("status")).toBeNull();
    await expect(canvasElement.querySelector("svg")).toHaveAttribute("aria-hidden", "true");
  },
};

export const ReducedMotionStopsRotation: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    // motion-reduce:animate-none is the only animation switch; the visual suite asserts the
    // rendered result under emulated prefers-reduced-motion.
    await expect(canvasElement.querySelector("svg")?.getAttribute("class") ?? "").toContain("motion-reduce:animate-none");
  },
};
