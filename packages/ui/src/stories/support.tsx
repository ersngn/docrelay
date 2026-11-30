/*
 * Story-only helpers (not exported from the package). All copy in stories is synthetic UI text;
 * no customer names, documents, e-mail addresses or tokens.
 */
import type { ReactNode } from "react";

export type StoryLocale = "tr" | "en";

/** Reads the toolbar locale (set on <html lang> by .storybook/preview.tsx). */
export function storyLocale(globals: Record<string, unknown>): StoryLocale {
  return globals.locale === "en" ? "en" : "tr";
}

/** Matrix page: one labelled section per variant group, wrapping on narrow widths. */
export function MatrixPage({ title, children }: { title: string; children: ReactNode }) {
  return (
    <main className="bg-dr-canvas text-dr-text p-4 tablet:p-6">
      <h1 className="type-section">{title}</h1>
      <div className="mt-4 flex flex-col gap-6">{children}</div>
    </main>
  );
}

export function MatrixSection({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="flex flex-col gap-3">
      <h2 className="type-label text-dr-muted">{title}</h2>
      <div className="flex flex-wrap items-start gap-3">{children}</div>
    </section>
  );
}
