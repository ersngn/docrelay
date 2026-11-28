import Link from "next/link";

import type { Dictionary } from "../content/index.ts";
import { NAV_KEYS, pathFor, type Locale } from "../lib/routes.ts";
import { Container } from "./Layout";
import { Wordmark } from "./Logo";

export function SiteFooter({ locale, dict }: { locale: Locale; dict: Dictionary }) {
  const productLinks = [...NAV_KEYS, "earlyAccess" as const];
  return (
    <footer data-theme="dark" className="band-navy">
      <Container className="py-14 tablet:py-16">
        <div className="grid gap-10 tablet:grid-cols-[1.4fr_1fr_1fr]">
          <div className="max-w-sm">
            <Link href={pathFor(locale, "home")} aria-label={dict.nav.home} className="focus-ring inline-block rounded-dr-md text-dr-text">
              <Wordmark />
            </Link>
            <p className="mt-4 text-[0.9375rem] leading-6 text-dr-muted">{dict.footer.tagline}</p>
            <p className="mt-4 inline-flex items-center gap-2 text-sm text-dr-muted">
              <span className="size-2 rounded-full bg-brand-amber" aria-hidden="true" />
              {dict.footer.status}
            </p>
          </div>

          <nav aria-labelledby="footer-product">
            <h2 id="footer-product" className="text-sm font-semibold text-dr-text">
              {dict.footer.productHeading}
            </h2>
            <ul className="mt-3 space-y-1">
              {productLinks.map((key) => (
                <li key={key}>
                  <Link href={pathFor(locale, key)} className="focus-ring inline-flex min-h-11 items-center rounded-dr-sm text-[0.9375rem] text-dr-muted hover:text-dr-text hover:underline">
                    {dict.nav[key]}
                  </Link>
                </li>
              ))}
            </ul>
          </nav>

          <div>
            <h2 className="text-sm font-semibold text-dr-text">{dict.footer.companyHeading}</h2>
            <ul className="mt-3 space-y-3 text-[0.9375rem] text-dr-muted">
              <li>{dict.footer.privacy}</li>
              <li>{dict.footer.legal}</li>
              <li>{dict.footer.preview}</li>
            </ul>
          </div>
        </div>
      </Container>
    </footer>
  );
}
