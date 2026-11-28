import type { Dictionary } from "../content/index.ts";
import { pathFor, type Locale } from "../lib/routes.ts";
import { ButtonLink } from "./ButtonLink";
import { Icon } from "./Icon";
import { Container, Eyebrow } from "./Layout";

/** Hero for inner pages. Exactly one h1 per page. */
export function PageHero({ eyebrow, title, lead, children }: { eyebrow: string; title: string; lead: string; children?: React.ReactNode }) {
  return (
    <div className="border-b border-dr-border bg-dr-surface">
      <Container className="py-14 tablet:py-20 desktop:py-24">
        <div className="max-w-[50rem]">
          <Eyebrow className="mb-4">{eyebrow}</Eyebrow>
          <h1 className="text-h1">{title}</h1>
          <p className="text-lead mt-5 max-w-[42rem] text-dr-muted">{lead}</p>
          {children}
        </div>
      </Container>
    </div>
  );
}

export function CheckList({ items, tone = "primary" }: { items: string[]; tone?: "primary" | "success" }) {
  const color = tone === "success" ? "text-dr-success" : "text-dr-primary";
  return (
    <ul className="space-y-3">
      {items.map((item) => (
        <li key={item} className="flex gap-3 text-[0.9375rem] leading-6">
          <Icon name="check" size={20} className={`mt-0.5 shrink-0 ${color}`} />
          <span>{item}</span>
        </li>
      ))}
    </ul>
  );
}

export function Faq({ dict, headingId }: { dict: Dictionary; headingId: string }) {
  const faq = dict.home.faq;
  return (
    <div className="grid gap-10 desktop:grid-cols-[1fr_2fr] desktop:gap-16">
      <h2 id={headingId} className="text-h2 desktop:sticky desktop:top-28 desktop:self-start">
        {faq.heading}
      </h2>
      <div className="divide-y divide-dr-border border-y border-dr-border">
        {faq.items.map((item) => (
          <details key={item.q} className="group">
            <summary className="focus-ring flex min-h-14 cursor-pointer items-center justify-between gap-6 rounded-dr-sm py-4 text-left text-[1.0625rem] leading-6 font-semibold">
              {item.q}
              <span className="faq-chevron flex size-8 shrink-0 items-center justify-center rounded-full border border-dr-border text-dr-primary" aria-hidden="true">
                <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round">
                  <path d="M7 2v10M2 7h10" />
                </svg>
              </span>
            </summary>
            <p className="max-w-[44rem] pb-5 text-[0.9375rem] leading-7 text-dr-muted">{item.a}</p>
          </details>
        ))}
      </div>
    </div>
  );
}

/** Founding Customer interest CTA. Copy is the approved draft in FOUNDING_COPY_TR_EN.md. */
export function FoundingCta({ locale, dict, headingId, showButton = true }: { locale: Locale; dict: Dictionary; headingId: string; showButton?: boolean }) {
  const f = dict.founding;
  return (
    <div data-theme="dark" className="band-navy relative overflow-hidden rounded-dr-xl">
      <div className="stage-grid absolute inset-0 opacity-60" aria-hidden="true" />
      <div className="relative grid gap-8 p-6 tablet:p-10 desktop:grid-cols-[1.5fr_1fr] desktop:items-end desktop:p-14">
        <div>
          <Eyebrow className="mb-3">{f.eyebrow}</Eyebrow>
          <h2 id={headingId} className="text-h2 text-dr-text">
            {f.heading}
          </h2>
          <p className="text-lead mt-4 max-w-[40rem] text-dr-muted">{f.body}</p>
          <p className="mt-4 inline-flex items-start gap-2 rounded-dr-md border border-dr-border px-3 py-2 text-sm leading-6 text-dr-text" data-testid="founding-preview-status">
            <Icon name="clock" size={18} className="mt-0.5 shrink-0 text-dr-primary" />
            {f.previewStatus}
          </p>
        </div>
        <div className="flex flex-col gap-4 desktop:items-start">
          {showButton ? (
            <ButtonLink href={pathFor(locale, "earlyAccess")} size="lg" arrow className="w-full tablet:w-auto">
              {f.cta}
            </ButtonLink>
          ) : null}
          <p className="flex gap-2 text-sm leading-6 text-dr-text">
            <Icon name="info" size={18} className="mt-0.5 shrink-0 text-dr-primary" />
            <strong className="font-semibold">{f.disclaimer}</strong>
          </p>
        </div>
      </div>
    </div>
  );
}
