import type { Meta, StoryObj } from "@storybook/nextjs-vite";
import { expect, userEvent, waitFor, within } from "storybook/test";

import { storyLocale } from "../../stories/support";
import { Button } from "../actions/Button";
import { TextField } from "../forms/TextField";
import { Drawer, DrawerClose, DrawerContent, DrawerTrigger } from "./Drawer";

const COPY = {
  tr: { open: "Kişiyi düzenle", title: "Kişiyi düzenle", description: "Değişiklikler yeni taleplerde kullanılır.", name: "Ad soyad", nameValue: "Deniz Örnek", email: "E-posta adresi", emailValue: "deniz@ornek.example", cancel: "Vazgeç", save: "Kaydet", close: "Kapat" },
  en: { open: "Edit contact", title: "Edit contact", description: "Changes apply to new requests.", name: "Full name", nameValue: "Deniz Example", email: "Email address", emailValue: "deniz@example.example", cancel: "Cancel", save: "Save", close: "Close" },
} as const;

function Example({ t, defaultOpen = false, side = "end" }: { t: (typeof COPY)["tr" | "en"]; defaultOpen?: boolean; side?: "start" | "end" | "bottom" }) {
  return (
    <Drawer defaultOpen={defaultOpen}>
      <DrawerTrigger asChild>
        <Button intent="secondary">{t.open}</Button>
      </DrawerTrigger>
      <DrawerContent
        side={side}
        title={t.title}
        description={t.description}
        closeLabel={t.close}
        footer={
          <>
            <DrawerClose asChild>
              <Button intent="secondary">{t.cancel}</Button>
            </DrawerClose>
            <Button>{t.save}</Button>
          </>
        }
      >
        <div className="flex flex-col gap-4">
          <TextField label={t.name} defaultValue={t.nameValue} />
          <TextField label={t.email} type="email" defaultValue={t.emailValue} />
        </div>
      </DrawerContent>
    </Drawer>
  );
}

const meta = {
  title: "Overlays/Drawer",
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
    const trigger = within(canvasElement).getByRole("button", { name: "Kişiyi düzenle" });
    trigger.focus();
    await userEvent.keyboard("{Enter}");
    const drawer = await body.findByRole("dialog", { name: "Kişiyi düzenle" });
    await expect(drawer).toHaveAccessibleDescription("Değişiklikler yeni taleplerde kullanılır.");
    await waitFor(() => expect(within(drawer).getByRole("textbox", { name: "Ad soyad" })).toHaveFocus());
    for (let i = 0; i < 6; i++) {
      await userEvent.tab();
      await expect(drawer.contains(document.activeElement)).toBe(true);
    }
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(body.queryByRole("dialog")).toBeNull());
    await expect(trigger).toHaveFocus();
  },
};

export const EndSideIsAnchoredToTheInlineEnd: Story = {
  tags: ["no-visual"],
  render: () => <Example t={COPY.tr} defaultOpen />,
  play: async () => {
    const drawer = await within(document.body).findByRole("dialog");
    const box = drawer.getBoundingClientRect();
    await expect(Math.round(box.right)).toBe(document.documentElement.clientWidth);
    await expect(box.height).toBeGreaterThanOrEqual(window.innerHeight - 1);
  },
};
