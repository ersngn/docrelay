import { CheckList, FoundingCta, PageHero } from "../components/Blocks";
import { ButtonLink } from "../components/ButtonLink";
import { ConceptPreview } from "../components/ConceptPreview";
import { EarlyAccessForm } from "../components/EarlyAccessForm";
import { Icon, type IconName } from "../components/Icon";
import { Container, Section, SectionHeading } from "../components/Layout";
import { PageShell } from "../components/PageShell";
import { getDictionary } from "../content/index.ts";
import { pathFor, type Locale } from "../lib/routes.ts";

const GROUP_ICONS: IconName[] = ["layers", "device", "eye", "bell", "users"];

function StatusChip({ text }: { text: string }) {
  return (
    <span className="inline-flex items-center gap-1.5 rounded-dr-full bg-dr-info-bg px-2.5 py-0.5 text-xs leading-5 font-semibold text-dr-info">
      <Icon name="clock" size={14} />
      {text}
    </span>
  );
}

export function FeaturesView({ locale }: { locale: Locale }) {
  const dict = getDictionary(locale);
  const f = dict.features;
  return (
    <PageShell locale={locale} page="features">
      <PageHero eyebrow={f.hero.eyebrow} title={f.hero.title} lead={f.hero.lead}>
        <p className="mt-6 flex max-w-[42rem] gap-2 rounded-dr-md bg-dr-info-bg p-4 text-sm leading-6 text-dr-info">
          <Icon name="info" size={18} className="mt-0.5 shrink-0" />
          {f.statusNote}
        </p>
      </PageHero>

      {f.groups.map((group, gi) => {
        const headingId = `feature-group-${gi}`;
        return (
          <Section key={group.title} labelledBy={headingId} tone={gi % 2 ? "surface" : "canvas"} className="!py-14 tablet:!py-16">
            <Container className="grid gap-8 desktop:grid-cols-[1fr_2.2fr] desktop:gap-16">
              <div className="flex items-start gap-4 desktop:flex-col">
                <span className="flex size-12 shrink-0 items-center justify-center rounded-dr-lg bg-brand-navy text-brand-sky">
                  <Icon name={GROUP_ICONS[gi] ?? "layers"} size={22} />
                </span>
                <h2 id={headingId} className="text-[1.5rem] leading-8 font-semibold tracking-[-0.02em] desktop:text-[1.75rem] desktop:leading-9">
                  {group.title}
                </h2>
              </div>
              <ul className="grid gap-4 tablet:grid-cols-3">
                {group.items.map((item) => (
                  <li key={item.title} className="flex flex-col rounded-dr-lg border border-dr-border bg-dr-surface p-5">
                    <h3 className="font-semibold">{item.title}</h3>
                    <p className="mt-2 flex-1 text-[0.9375rem] leading-6 text-dr-muted">{item.body}</p>
                    <div className="mt-4">
                      <StatusChip text={dict.common.planned} />
                    </div>
                  </li>
                ))}
              </ul>
            </Container>
          </Section>
        );
      })}

      <Section labelledBy="not-included-heading" tone="navy">
        <Container className="grid gap-10 desktop:grid-cols-2 desktop:gap-16">
          <SectionHeading id="not-included-heading" heading={f.notIncluded.heading} lead={f.notIncluded.lead} />
          <ul className="grid gap-3 tablet:grid-cols-2">
            {f.notIncluded.items.map((item) => (
              <li key={item} className="flex items-center gap-3 rounded-dr-lg border border-dr-border p-4 text-[0.9375rem] leading-6">
                <Icon name="minus" size={18} className="shrink-0 text-dr-muted" />
                {item}
              </li>
            ))}
          </ul>
        </Container>
      </Section>

      <ClosingCta locale={locale} />
    </PageShell>
  );
}

export function HowItWorksView({ locale }: { locale: Locale }) {
  const dict = getDictionary(locale);
  const h = dict.howItWorks;
  const icons: IconName[] = ["send", "upload", "shieldCheck"];
  return (
    <PageShell locale={locale} page="howItWorks">
      <PageHero eyebrow={h.hero.eyebrow} title={h.hero.title} lead={h.hero.lead} />

      <section aria-labelledby="steps-heading" className="py-16 tablet:py-20">
        <h2 id="steps-heading" className="sr-only">
          {h.hero.eyebrow}
        </h2>
        <Container>
          <ol className="relative space-y-6">
            {h.steps.map((step, i) => (
              <li key={step.title} className="grid gap-6 rounded-dr-xl border border-dr-border bg-dr-surface p-6 tablet:p-8 desktop:grid-cols-[auto_1fr_1fr] desktop:gap-12 desktop:p-10">
                <span className="flex size-14 items-center justify-center rounded-full bg-brand-navy text-brand-sky" aria-hidden="true">
                  <Icon name={icons[i] ?? "check"} size={24} />
                </span>
                <div>
                  <p className="text-sm font-semibold text-dr-primary">{step.label}</p>
                  <h3 className="mt-1 text-[1.5rem] leading-8 font-semibold tracking-[-0.02em]">{step.title}</h3>
                  <p className="mt-3 text-[0.9375rem] leading-7 text-dr-muted">{step.body}</p>
                </div>
                <div className="border-t border-dr-border pt-6 desktop:border-t-0 desktop:border-l desktop:pt-0 desktop:pl-12">
                  <CheckList items={step.points} />
                </div>
              </li>
            ))}
          </ol>
        </Container>
      </section>

      <Section labelledBy="roles-heading" tone="surface">
        <Container className="grid items-center gap-12 desktop:grid-cols-[1fr_1.1fr]">
          <div>
            <h2 id="roles-heading" className="text-h2">
              {h.roles.heading}
            </h2>
            <div className="mt-8 space-y-6">
              {h.roles.items.map((r, i) => (
                <div key={r.title} className="flex gap-4">
                  <span className="flex size-10 shrink-0 items-center justify-center rounded-dr-md bg-dr-subtle text-dr-primary">
                    <Icon name={i === 0 ? "users" : "device"} size={20} />
                  </span>
                  <div>
                    <h3 className="text-lg leading-7 font-semibold">{r.title}</h3>
                    <p className="mt-1 text-[0.9375rem] leading-6 text-dr-muted">{r.body}</p>
                  </div>
                </div>
              ))}
            </div>
          </div>
          <ConceptPreview dict={dict} />
        </Container>
      </Section>

      <Section labelledBy="reminders-heading">
        <Container>
          <div className="flex flex-col gap-6 rounded-dr-xl border border-dr-border bg-dr-surface p-6 tablet:flex-row tablet:p-10">
            <span className="flex size-12 shrink-0 items-center justify-center rounded-dr-lg bg-dr-warning-bg text-dr-warning">
              <Icon name="bell" size={22} />
            </span>
            <div className="max-w-[46rem]">
              <h2 id="reminders-heading" className="text-[1.5rem] leading-8 font-semibold tracking-[-0.02em]">
                {h.reminders.heading}
              </h2>
              <p className="mt-3 text-[0.9375rem] leading-7 text-dr-muted">{h.reminders.body}</p>
            </div>
          </div>
        </Container>
      </Section>

      <ClosingCta locale={locale} />
    </PageShell>
  );
}

export function UseCasesView({ locale }: { locale: Locale }) {
  const dict = getDictionary(locale);
  const u = dict.useCases;
  return (
    <PageShell locale={locale} page="useCases">
      <PageHero eyebrow={u.hero.eyebrow} title={u.hero.title} lead={u.hero.lead} />
      <section aria-labelledby="usecase-list-heading" className="py-16 tablet:py-20">
        <h2 id="usecase-list-heading" className="sr-only">
          {u.hero.eyebrow}
        </h2>
        <Container>
          <ul className="grid gap-5 tablet:grid-cols-2 desktop:grid-cols-4">
            {u.items.map((item, i) => (
              <li key={item.title} className="flex flex-col rounded-dr-xl border border-dr-border bg-dr-surface p-6">
                <span className="text-sm font-semibold text-dr-primary tabular-nums" aria-hidden="true">
                  {String(i + 1).padStart(2, "0")}
                </span>
                <h3 className="mt-3 text-lg leading-7 font-semibold">{item.title}</h3>
                <p className="mt-2 text-[0.9375rem] leading-6 text-dr-muted">{item.who}</p>
                <div className="mt-5 border-t border-dr-border pt-4">
                  <p className="text-xs font-semibold tracking-[0.06em] text-dr-muted uppercase">{u.documentsLabel}</p>
                  <ul className="mt-3 space-y-2">
                    {item.documents.map((d) => (
                      <li key={d} className="flex items-center gap-2 text-sm">
                        <Icon name="file" size={16} className="shrink-0 text-dr-control" />
                        {d}
                      </li>
                    ))}
                  </ul>
                </div>
              </li>
            ))}
          </ul>
        </Container>
      </section>

      <Section labelledBy="usecase-closing-heading" tone="surface">
        <Container className="flex flex-col items-start gap-6 desktop:flex-row desktop:items-center desktop:justify-between">
          <SectionHeading id="usecase-closing-heading" heading={u.closing.heading} lead={u.closing.body} />
          <ButtonLink href={pathFor(locale, "earlyAccess")} size="lg" arrow>
            {dict.common.getEarlyAccess}
          </ButtonLink>
        </Container>
      </Section>
    </PageShell>
  );
}

export function SecurityView({ locale }: { locale: Locale }) {
  const dict = getDictionary(locale);
  const s = dict.security;
  const icons: IconName[] = ["layers", "lock", "shieldCheck", "link", "history", "eye"];
  return (
    <PageShell locale={locale} page="security">
      <PageHero eyebrow={s.hero.eyebrow} title={s.hero.title} lead={s.hero.lead}>
        <div className="mt-8 flex max-w-[44rem] gap-3 rounded-dr-lg border border-dr-warning/40 bg-dr-warning-bg p-5 text-dr-warning" data-testid="security-status">
          <Icon name="alert" size={22} className="mt-0.5 shrink-0" />
          <div>
            <p className="font-semibold">{s.status.title}</p>
            <p className="mt-1 text-[0.9375rem] leading-6">{s.status.body}</p>
          </div>
        </div>
      </PageHero>

      <Section labelledBy="principles-heading">
        <Container>
          <h2 id="principles-heading" className="text-h2">
            {s.principlesHeading}
          </h2>
          <ul className="mt-10 grid gap-5 tablet:grid-cols-2 desktop:grid-cols-3">
            {s.principles.map((p, i) => (
              <li key={p.title} className="rounded-dr-xl border border-dr-border bg-dr-surface p-6">
                <span className="flex size-11 items-center justify-center rounded-dr-lg bg-dr-info-bg text-dr-info">
                  <Icon name={icons[i] ?? "shield"} size={22} />
                </span>
                <h3 className="mt-4 text-lg leading-7 font-semibold">{p.title}</h3>
                <p className="mt-2 text-[0.9375rem] leading-6 text-dr-muted">{p.body}</p>
                <div className="mt-4">
                  <StatusChip text={dict.common.planned} />
                </div>
              </li>
            ))}
          </ul>
        </Container>
      </Section>

      <Section labelledBy="not-claimed-heading" tone="navy">
        <Container className="grid gap-10 desktop:grid-cols-2 desktop:gap-16">
          <h2 id="not-claimed-heading" className="text-h2">
            {s.notClaimed.heading}
          </h2>
          <ul className="space-y-4">
            {s.notClaimed.items.map((item) => (
              <li key={item} className="flex gap-3 text-[1.0625rem] leading-7">
                <Icon name="minus" size={20} className="mt-1 shrink-0 text-dr-muted" />
                {item}
              </li>
            ))}
          </ul>
        </Container>
      </Section>

      <Section labelledBy="contact-heading" tone="surface">
        <Container>
          <SectionHeading id="contact-heading" heading={s.contact.heading} lead={s.contact.body} />
        </Container>
      </Section>
    </PageShell>
  );
}

export function EarlyAccessView({ locale }: { locale: Locale }) {
  const dict = getDictionary(locale);
  const e = dict.earlyAccess;
  return (
    <PageShell locale={locale} page="earlyAccess">
      <PageHero eyebrow={e.hero.eyebrow} title={e.hero.title} lead={e.hero.lead} />
      <section aria-labelledby="founding-heading" className="pt-12 tablet:pt-16">
        <Container>
          <FoundingCta locale={locale} dict={dict} headingId="founding-heading" showButton={false} />
        </Container>
      </section>
      <div className="py-12 tablet:py-16 desktop:py-20">
        <Container className="grid gap-10 desktop:grid-cols-[1.4fr_1fr] desktop:gap-14">
          <div>
            <EarlyAccessForm dict={dict} />
          </div>
          <aside className="space-y-8" aria-label={e.benefits.heading}>
            <div>
              <h2 className="text-xl leading-7 font-semibold">{e.benefits.heading}</h2>
              <p className="mt-1 text-sm leading-5 text-dr-muted">{e.benefits.lead}</p>
              <div className="mt-4">
                <CheckList items={e.benefits.items} />
              </div>
            </div>
            <div className="rounded-dr-xl border border-dr-border bg-dr-surface p-6">
              <h2 className="flex items-center gap-2 text-xl leading-7 font-semibold">
                <Icon name="lock" size={20} className="text-dr-primary" />
                {e.privacy.heading}
              </h2>
              <ul className="mt-4 space-y-3 text-[0.9375rem] leading-6 text-dr-muted">
                {e.privacy.items.map((item) => (
                  <li key={item} className="flex gap-2">
                    <Icon name="info" size={18} className="mt-0.5 shrink-0 text-dr-control" />
                    {item}
                  </li>
                ))}
              </ul>
            </div>
          </aside>
        </Container>
      </div>
    </PageShell>
  );
}

function ClosingCta({ locale }: { locale: Locale }) {
  const dict = getDictionary(locale);
  return (
    <section aria-labelledby="founding-heading" className="py-16 tablet:py-20">
      <Container>
        <FoundingCta locale={locale} dict={dict} headingId="founding-heading" />
      </Container>
    </section>
  );
}
