import { SkipLink } from "@docrelay/ui/skip-link";
import type { ReactNode } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import { auth } from "../../lib/i18n/messages/auth.ts";
import { common } from "../../lib/i18n/messages/common.ts";
import { LocaleSwitch } from "../LocaleSwitch.tsx";
import { ThemeSelector } from "../ThemeSelector.tsx";
import { BrandMark } from "./BrandMark.tsx";

/*
 * Frame of the pre-authentication pages (design file "Authentication layout", AUTH-01 to AUTH-03):
 * a navy brand panel beside a form column of 30rem.
 *
 * The design file has one desktop frame. Below the desktop breakpoint the panel becomes a brand bar
 * above the form, so the form is the first thing on a phone. The panel always uses the dark theme's
 * tokens on the brand navy, whatever the page theme is; the form column follows the page theme.
 * The example card is an illustration, not data, and is hidden from assistive technology.
 */
export function AuthFrame({ locale, children }: { locale: Locale; children: ReactNode }) {
  const copy = auth[locale].frame;
  const brand = common[locale].brand;
  return (
    <div className="flex min-h-dvh flex-col bg-dr-surface text-dr-text desktop:flex-row">
      <SkipLink href="#main-content">{common[locale].skip}</SkipLink>
      <header
        data-theme="dark"
        className="flex shrink-0 flex-col gap-7 bg-[var(--dr-brand-navy)] px-4 py-3 text-dr-text tablet:px-6 desktop:w-[35rem] desktop:p-12"
      >
        <p className="flex items-center gap-3 text-xl/8 font-bold desktop:text-2xl/9">
          <BrandMark />
          {brand}
        </p>
        <div className="hidden flex-col gap-7 desktop:flex desktop:pt-[7.5rem]">
          <p className="type-display text-balance">
            {copy.headline.map((line) => (
              <span key={line} className="block">
                {line}
              </span>
            ))}
          </p>
          <p className="max-w-[27rem] type-body-lg text-dr-muted">{copy.body}</p>
          <div aria-hidden="true" className="flex max-w-[28rem] flex-col gap-3.5 rounded-dr-lg bg-dr-subtle p-5">
            <p className="type-section">{copy.exampleTitle}</p>
            <p className="type-body text-dr-muted">{copy.exampleStatus}</p>
            <div className="h-2 rounded-dr-full bg-dr-border">
              <div className="h-2 w-3/5 rounded-dr-full bg-dr-primary" />
            </div>
          </div>
          <p className="whitespace-pre-wrap text-[0.8125rem]/[1.125rem] font-medium text-dr-muted">{copy.footer}</p>
        </div>
      </header>
      <div className="flex min-w-0 flex-1 flex-col px-4 pb-12 pt-4 tablet:px-6 desktop:pt-16">
        <div className="mx-auto flex w-full max-w-[30rem] flex-col">
          <div className="-ms-3 flex min-h-11 flex-wrap items-center justify-between gap-2">
            <LocaleSwitch locale={locale} />
            <ThemeSelector labels={common[locale].theme} />
          </div>
          <main id="main-content" tabIndex={-1} className="pt-6 focus:outline-none desktop:pt-10">
            {children}
          </main>
        </div>
      </div>
    </div>
  );
}
