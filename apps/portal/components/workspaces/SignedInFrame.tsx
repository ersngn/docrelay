import { SkipLink } from "@docrelay/ui/skip-link";
import type { ReactNode } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import { common } from "../../lib/i18n/messages/common.ts";
import { shell } from "../../lib/i18n/messages/shell.ts";
import { LocaleSwitch } from "../LocaleSwitch.tsx";
import { ThemeSelector } from "../ThemeSelector.tsx";
import { SignOutButton } from "../auth/SignOutButton.tsx";

/*
 * Frame of the signed-in pages outside a workspace (W01 selection and onboarding, AUTH-04): brand, language, theme and
 * sign-out, and (I04) the link to account security. It shows no workspace, membership or account data; pages render their
 * own, after their server-side checks.
 */
export function SignedInFrame({ locale, children }: { locale: Locale; children: ReactNode }) {
  const copy = common[locale];
  const chrome = shell[locale];
  return (
    <div className="flex min-h-dvh flex-col bg-dr-canvas text-dr-text">
      <SkipLink href="#main-content">{copy.skip}</SkipLink>
      <header className="flex min-h-16 flex-wrap items-center justify-between gap-2 border-b border-dr-border bg-dr-surface px-4 tablet:px-6">
        <span className="type-section">{copy.brand}</span>
        <div className="flex flex-wrap items-center gap-2">
          <LocaleSwitch locale={locale} />
          <ThemeSelector labels={copy.theme} />
          <a href={`/${locale}/account`} className="rounded-dr-md px-2 py-1 type-body font-semibold text-dr-link underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus" data-account-link>
            {chrome.account}
          </a>
          <SignOutButton locale={locale} label={chrome.signOut} failedText={chrome.signOutFailed} size="sm" />
        </div>
      </header>
      <main id="main-content" tabIndex={-1} className="mx-auto w-full max-w-[40rem] flex-1 px-4 py-10 focus:outline-none">
        {children}
      </main>
    </div>
  );
}
