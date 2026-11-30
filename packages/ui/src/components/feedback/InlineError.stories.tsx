import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, within } from "storybook/test";

import { MatrixPage, MatrixSection, storyLocale } from "../../stories/support";
import { InlineError } from "./InlineError";

const COPY = {
  tr: { title: "Satır içi hata", short: "Bu alan zorunludur.", long: "Dosya biçimi desteklenmiyor. PDF, JPG veya PNG yükleyin; dosya boyutu sınırını yöneticinize sorun." },
  en: { title: "Inline error", short: "This field is required.", long: "This file type is not supported. Upload a PDF, JPG or PNG; ask your administrator about the size limit." },
} as const;

const meta = {
  title: "Feedback/InlineError",
  component: InlineError,
  args: { children: "Bu alan zorunludur." },
} satisfies Meta<typeof InlineError>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  parameters: { layout: "fullscreen" },
  render: (_args, { globals }) => {
    const t = COPY[storyLocale(globals)];
    return (
      <MatrixPage title={t.title}>
        <MatrixSection title={t.title}>
          <div className="flex w-full max-w-md flex-col gap-3">
            <InlineError>{t.short}</InlineError>
            <InlineError>{t.long}</InlineError>
          </div>
        </MatrixSection>
      </MatrixPage>
    );
  },
};

export const IconAndTextNotColourAlone: Story = {
  tags: ["no-visual"],
  args: { id: "email-error" },
  play: async ({ canvasElement }) => {
    const error = within(canvasElement).getByText("Bu alan zorunludur.").closest("[data-inline-error]");
    await expect(error).toHaveAttribute("id", "email-error");
    await expect(error?.querySelector("svg")).toHaveAttribute("aria-hidden", "true");
    await expect(error).not.toHaveAttribute("role");
  },
};

export const LiveWhenShownAfterSubmit: Story = {
  tags: ["no-visual"],
  args: { live: true },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByRole("alert")).toHaveTextContent("Bu alan zorunludur.");
  },
};
