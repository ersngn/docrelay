import { RecipientShell } from "@docrelay/ui/recipient-shell";
import { SkipLink } from "@docrelay/ui/skip-link";
import type { ReactNode } from "react";

import type { Locale } from "../lib/i18n/locales.ts";
import { common } from "../lib/i18n/messages/common.ts";
import { LocaleSwitch } from "./LocaleSwitch.tsx";
import { ThemeSelector } from "./ThemeSelector.tsx";

/*
 * Standalone frame for pages without a verified shell: portal entry, access denials, not-found and
 * full-page errors. It shows only the brand and the language switch: no navigation and no workspace,
 * organisation or recipient data. The recipient surface keeps its own neutral pre-auth shell.
 * Usable from Server and Client Components (imports only the client-safe `common` namespace).
 */
export function PortalFrame({ locale, surface = "business", children }: { locale: Locale; surface?: "business" | "recipient" | "ops"; children: ReactNode }) {
  const copy = common[locale];
  if (surface === "recipient") return <RecipientShellFrame locale={locale}>{children}</RecipientShellFrame>;
  return (
    <div className="flex min-h-dvh flex-col bg-dr-canvas text-dr-text">
      <SkipLink href="#main-content">{copy.skip}</SkipLink>
      <header className="flex min-h-16 flex-wrap items-center justify-between gap-2 border-b border-dr-border bg-dr-surface px-4 tablet:px-6">
        <span className="type-section">{copy.brand}</span>
        <div className="flex flex-wrap items-center gap-2">
          <LocaleSwitch locale={locale} />
          <ThemeSelector labels={copy.theme} />
        </div>
      </header>
      <main id="main-content" tabIndex={-1} className="mx-auto w-full max-w-[40rem] flex-1 px-4 py-10 focus:outline-none">
        {children}
      </main>
    </div>
  );
}

/* Recipient pre-auth frame: product label only, never an organisation name (UX REC-01). */
function RecipientShellFrame({ locale, children }: { locale: Locale; children: ReactNode }) {
  const copy = common[locale];
  return (
    <RecipientShell skipLinkLabel={copy.skip} productLabel={copy.recipientProduct} footer={copy.recipientFooter} headerContent={<LocaleSwitch locale={locale} />}>
      {children}
    </RecipientShell>
  );
}
