import type { ReactNode } from "react";

import { getDictionary } from "../content/index.ts";
import type { Locale, PageKey } from "../lib/routes.ts";
import { Icon } from "./Icon";
import { SiteFooter } from "./SiteFooter";
import { SiteHeader } from "./SiteHeader";

/** Shared page frame: skip link, honest preview notice, header, main landmark and footer. */
export function PageShell({ locale, page, children }: { locale: Locale; page: PageKey; children: ReactNode }) {
  const dict = getDictionary(locale);
  return (
    <>
      <a
        href="#main"
        className="sr-only z-50 rounded-dr-md bg-dr-primary px-4 py-3 font-semibold text-dr-on-primary focus:not-sr-only focus:fixed focus:top-3 focus:left-3 focus-ring"
      >
        {dict.common.skipToContent}
      </a>
      <aside aria-label={dict.meta.previewLabel} data-theme="dark" className="band-navy">
        <p className="mx-auto flex max-w-[75rem] items-center justify-center gap-2 px-4 py-2 text-center text-[0.8125rem] leading-5 text-dr-muted">
          <Icon name="info" size={16} className="shrink-0 text-brand-sky" />
          {dict.meta.previewNotice}
        </p>
      </aside>
      <SiteHeader locale={locale} page={page} dict={dict} />
      <main id="main" tabIndex={-1} className="outline-none">
        {children}
      </main>
      <SiteFooter locale={locale} dict={dict} />
    </>
  );
}
