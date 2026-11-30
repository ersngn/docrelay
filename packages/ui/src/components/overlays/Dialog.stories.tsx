import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, waitFor, within } from "storybook/test";

import { storyLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { TextField } from "../forms/TextField";
import { Dialog, DialogClose, DialogContent, DialogTrigger } from "./Dialog";

const COPY = {
  tr: { open: "Şablonu yeniden adlandır", title: "Şablonu yeniden adlandır", description: "Yeni ad yalnızca bu çalışma alanında görünür.", field: "Şablon adı", value: "Tedarikçi kayıt belgeleri", cancel: "Vazgeç", save: "Kaydet", close: "Kapat" },
  en: { open: "Rename template", title: "Rename template", description: "The new name is only visible in this workspace.", field: "Template name", value: "Supplier onboarding documents", cancel: "Cancel", save: "Save", close: "Close" },
} as const;

function Example({ t, defaultOpen = false }: { t: (typeof COPY)["tr" | "en"]; defaultOpen?: boolean }) {
  return (
    <Dialog defaultOpen={defaultOpen}>
      <DialogTrigger asChild>
        <Button intent="secondary">{t.open}</Button>
      </DialogTrigger>
      <DialogContent
        title={t.title}
        description={t.description}
        closeLabel={t.close}
        footer={
          <>
            <DialogClose asChild>
              <Button intent="secondary">{t.cancel}</Button>
            </DialogClose>
            <Button>{t.save}</Button>
          </>
        }
      >
        <TextField label={t.field} defaultValue={t.value} />
      </DialogContent>
    </Dialog>
  );
}

const meta = {
  title: "Overlays/Dialog",
  component: Example,
  args: { t: COPY.tr },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof Example>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Matrix: Story = {
  render: (_args, { globals }) => (
    <div className="min-h-[40rem] bg-dr-canvas p-4">
      <Example t={COPY[storyLocale(globals)]} defaultOpen />
    </div>
  ),
};

export const FocusTrapEscapeAndRestore: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const body = within(document.body);
    const trigger = within(canvasElement).getByRole("button", { name: "Şablonu yeniden adlandır" });
    await userEvent.tab();
    await expect(trigger).toHaveFocus();
    await userEvent.keyboard("{Enter}");

    const dialog = await body.findByRole("dialog", { name: "Şablonu yeniden adlandır" });
    await expect(dialog).toHaveAccessibleDescription("Yeni ad yalnızca bu çalışma alanında görünür.");
    // Focus moves into the dialog, to the first field.
    await waitFor(() => expect(within(dialog).getByRole("textbox", { name: "Şablon adı" })).toHaveFocus());

    // Tab cycles inside the dialog only (trap), in both directions.
    const focusables = [
      within(dialog).getByRole("textbox", { name: "Şablon adı" }),
      within(dialog).getByRole("button", { name: "Vazgeç" }),
      within(dialog).getByRole("button", { name: "Kaydet" }),
      within(dialog).getByRole("button", { name: "Kapat" }),
    ];
    for (const next of [...focusables.slice(1), focusables[0]]) {
      await userEvent.tab();
      await expect(next).toHaveFocus();
    }
    await userEvent.tab({ shift: true });
    await expect(focusables[3]).toHaveFocus();

    // Escape closes safely and focus returns to the trigger.
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(body.queryByRole("dialog")).toBeNull());
    await expect(trigger).toHaveFocus();
  },
};

export const CancelRestoresFocus: Story = {
  tags: ["no-visual"],
  play: async ({ canvasElement }) => {
    const body = within(document.body);
    const trigger = within(canvasElement).getByRole("button", { name: "Şablonu yeniden adlandır" });
    await userEvent.click(trigger);
    const dialog = await body.findByRole("dialog");
    await userEvent.click(within(dialog).getByRole("button", { name: "Vazgeç" }));
    await waitFor(() => expect(body.queryByRole("dialog")).toBeNull());
    await expect(trigger).toHaveFocus();
  },
};
