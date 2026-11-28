import Link from "next/link";

import type { Dictionary } from "../content/index.ts";
import { NAV_KEYS, pathFor, type Locale, type PageKey } from "../lib/routes.ts";
import { ButtonLink } from "./ButtonLink";
import { Icon } from "./Icon";
import { Wordmark } from "./Logo";
import { MobileNav } from "./MobileNav";

export function SiteHeader({ locale, page, dict }: { locale: Locale; page: PageKey; dict: Dictionary }) {
  const other: Locale = locale === "tr" ? "en" : "tr";
  const items = NAV_KEYS.map((key) => ({ href: pathFor(locale, key), label: dict.nav[key], current: key === page }));
  const language = {
    href: pathFor(other, page),
    name: dict.language.otherName,
    label: dict.language.otherLabel,
    code: dict.language.otherCode,
    lang: other,
  };
  const cta = { href: pathFor(locale, "earlyAccess"), label: dict.common.getEarlyAccess };

  return (
    <header className="sticky top-0 z-40 border-b border-dr-border bg-dr-surface/95 backdrop-blur supports-[backdrop-filter]:bg-dr-surface/85">
      <div className="relative mx-auto flex h-[var(--mk-header)] max-w-[75rem] items-center justify-between gap-4 px-4 tablet:px-6 desktop:px-8">
        <Link
          href={pathFor(locale, "home")}
          aria-label={dict.nav.home}
          aria-current={page === "home" ? "page" : undefined}
          className="focus-ring -mx-1 rounded-dr-md px-1 py-1 text-dr-text"
        >
          <Wordmark />
        </Link>

        <nav aria-label={dict.nav.label} className="hidden desktop:block">
          <ul className="flex items-center gap-1">
            {items.map((item) => (
              <li key={item.href}>
                <Link
                  href={item.href}
                  aria-current={item.current ? "page" : undefined}
                  className="focus-ring relative inline-flex min-h-11 items-center rounded-dr-md px-3 text-[0.9375rem] font-medium text-dr-muted hover:text-dr-text aria-[current=page]:text-dr-text aria-[current=page]:after:absolute aria-[current=page]:after:inset-x-3 aria-[current=page]:after:bottom-1.5 aria-[current=page]:after:h-0.5 aria-[current=page]:after:rounded-full aria-[current=page]:after:bg-dr-primary"
                >
                  {item.label}
                </Link>
              </li>
            ))}
          </ul>
        </nav>

        <div className="hidden items-center gap-2 desktop:flex">
          <a
            href={language.href}
            hrefLang={language.lang}
            lang={language.lang}
            aria-label={language.label}
            className="focus-ring inline-flex min-h-11 items-center gap-1.5 rounded-dr-md px-3 text-[0.9375rem] font-medium text-dr-muted hover:bg-dr-subtle hover:text-dr-text"
          >
            <Icon name="globe" size={18} />
            {language.name}
          </a>
          <ButtonLink href={cta.href} className="whitespace-nowrap">
            {cta.label}
          </ButtonLink>
        </div>

        <div className="flex items-center gap-1 desktop:hidden">
          <a
            href={language.href}
            hrefLang={language.lang}
            lang={language.lang}
            aria-label={`${language.code} · ${language.label}`}
            className="focus-ring inline-flex min-h-11 min-w-11 items-center justify-center gap-1 rounded-dr-md px-2 text-sm font-semibold text-dr-muted hover:bg-dr-subtle"
          >
            <span aria-hidden="true">{language.code}</span>
          </a>
          <MobileNav
            items={items}
            navLabel={dict.nav.label}
            openLabel={dict.nav.openMenu}
            closeLabel={dict.nav.closeMenu}
            cta={cta}
            language={language}
          />
        </div>
      </div>
    </header>
  );
}
