import Link from "next/link";

import { CheckList, Faq, FoundingCta } from "../components/Blocks";
import { ButtonLink } from "../components/ButtonLink";
import { ConceptLabel, ConceptPreview, RecipientConcept } from "../components/ConceptPreview";
import { Icon, type IconName } from "../components/Icon";
import { Container, Eyebrow, Section, SectionHeading } from "../components/Layout";
import { PageShell } from "../components/PageShell";
import { WorkflowSteps } from "../components/WorkflowSteps";
import { getDictionary } from "../content/index.ts";
import { pathFor, type Locale } from "../lib/routes.ts";

const CHANNEL_ICONS: IconName[] = ["mail", "chat", "folder", "refresh"];
// Deliberately uneven offsets: the "today" column should read as scattered, the answer as aligned.
const SCATTER = ["desktop:translate-x-0", "desktop:translate-x-8", "desktop:-translate-x-2", "desktop:translate-x-5"];

export function HomeView({ locale }: { locale: Locale }) {
  const dict = getDictionary(locale);
  const h = dict.home;
  return (
    <PageShell locale={locale} page="home">
      {/* 1. Hero */}
      <div className="overflow-hidden border-b border-dr-border">
        <Container className="grid items-center gap-12 py-14 tablet:py-20 desktop:grid-cols-[1.2fr_1fr] desktop:gap-14 desktop:py-24">
          <div>
            <Eyebrow className="mb-5">{h.hero.eyebrow}</Eyebrow>
            <h1 className="text-display">
              <span className="block">{h.hero.titleLead}</span>
              <span className="block text-dr-primary">{h.hero.titleRest}</span>
            </h1>
            <p className="text-lead mt-6 max-w-[38rem] text-dr-muted">{h.hero.lead}</p>
            <div className="mt-8 flex flex-col gap-3 tablet:flex-row">
              <ButtonLink href={pathFor(locale, "earlyAccess")} size="lg" arrow>
                {dict.common.getEarlyAccess}
              </ButtonLink>
              <ButtonLink href={pathFor(locale, "howItWorks")} size="lg" variant="secondary">
                {dict.common.seeHowItWorks}
              </ButtonLink>
            </div>
            <p className="mt-6 inline-flex items-center gap-2 text-sm font-medium text-dr-muted">
              <span className="size-2 rounded-full bg-brand-amber" aria-hidden="true" />
              {h.hero.status}
            </p>
          </div>
          <ConceptPreview dict={dict} />
        </Container>
      </div>

      {/* 2. Problem */}
      <Section labelledBy="problem-heading" tone="surface">
        <Container>
          <SectionHeading id="problem-heading" eyebrow={h.problem.eyebrow} heading={h.problem.heading} lead={h.problem.lead} />
          <div className="mt-12 grid items-center gap-8 desktop:grid-cols-[1fr_auto_1fr] desktop:gap-10">
            <div>
              <h3 className="mb-4 text-sm font-semibold tracking-[0.06em] text-dr-muted uppercase">{h.problem.before}</h3>
              <ul className="space-y-3">
                {h.problem.channels.map((c, i) => (
                  <li key={c.label} className={`flex items-start gap-4 rounded-dr-lg border border-dashed border-dr-control bg-dr-canvas p-4 ${SCATTER[i] ?? ""}`}>
                    <span className="flex size-10 shrink-0 items-center justify-center rounded-dr-md bg-dr-surface text-dr-control">
                      <Icon name={CHANNEL_ICONS[i] ?? "file"} size={20} />
                    </span>
                    <span>
                      <span className="block font-semibold">{c.label}</span>
                      <span className="block text-sm leading-5 text-dr-muted">{c.detail}</span>
                    </span>
                  </li>
                ))}
              </ul>
            </div>
            <span className="mx-auto flex size-12 rotate-90 items-center justify-center rounded-full bg-dr-subtle text-dr-primary desktop:rotate-0" aria-hidden="true">
              <Icon name="arrowRight" size={22} />
            </span>
            <div data-theme="dark" className="band-navy rounded-dr-xl p-6 tablet:p-8">
              <h3 className="mb-5 text-sm font-semibold tracking-[0.06em] text-dr-muted uppercase">{h.problem.after}</h3>
              <CheckList items={h.problem.resolution} tone="success" />
            </div>
          </div>
        </Container>
      </Section>

      {/* 3. Workflow */}
      <Section labelledBy="workflow-heading" tone="navy">
        <Container>
          <SectionHeading id="workflow-heading" eyebrow={h.workflow.eyebrow} heading={h.workflow.heading} lead={h.workflow.lead} align="center" />
          <div className="mt-14">
            <WorkflowSteps steps={h.workflow.steps} />
          </div>
          <div className="mt-12 text-center">
            <Link href={pathFor(locale, "howItWorks")} className="focus-ring inline-flex min-h-11 items-center gap-2 rounded-dr-md px-2 font-semibold text-dr-link hover:underline">
              {dict.common.seeHowItWorks}
              <Icon name="arrowRight" size={18} />
            </Link>
          </div>
        </Container>
      </Section>

      {/* 4. Recipient concept */}
      <Section labelledBy="preview-heading">
        <Container className="grid items-center gap-12 desktop:grid-cols-[1.1fr_1fr]">
          <div>
            <SectionHeading id="preview-heading" eyebrow={h.preview.eyebrow} heading={h.preview.heading} lead={h.preview.lead} />
            <div className="mt-6 flex flex-col items-start gap-3">
              <ConceptLabel text={dict.common.conceptLabel} />
              <p className="text-sm leading-5 text-dr-muted">{h.preview.note}</p>
            </div>
          </div>
          <RecipientConcept dict={dict} />
        </Container>
      </Section>

      {/* 5. Use cases */}
      <Section labelledBy="usecases-heading" tone="surface">
        <Container>
          <SectionHeading id="usecases-heading" eyebrow={h.useCases.eyebrow} heading={h.useCases.heading} lead={h.useCases.lead} />
          <ul className="mt-12 grid gap-px overflow-hidden rounded-dr-xl border border-dr-border bg-dr-border tablet:grid-cols-2 desktop:grid-cols-4">
            {dict.useCases.items.map((u) => (
              <li key={u.title} className="bg-dr-surface p-5">
                <h3 className="font-semibold">{u.title}</h3>
                <p className="mt-1.5 text-sm leading-5 text-dr-muted">{u.who}</p>
              </li>
            ))}
          </ul>
          <div className="mt-8">
            <ButtonLink href={pathFor(locale, "useCases")} variant="secondary" arrow>
              {h.useCases.cta}
            </ButtonLink>
          </div>
        </Container>
      </Section>

      {/* 6. Security */}
      <Section labelledBy="security-heading">
        <Container className="grid gap-10 desktop:grid-cols-2 desktop:gap-16">
          <div>
            <SectionHeading id="security-heading" eyebrow={h.security.eyebrow} heading={h.security.heading} lead={h.security.lead} />
            <div className="mt-8">
              <ButtonLink href={pathFor(locale, "security")} variant="secondary" arrow>
                {h.security.cta}
              </ButtonLink>
            </div>
          </div>
          <ul className="grid gap-3 tablet:grid-cols-2 desktop:grid-cols-1">
            {h.security.points.map((point) => (
              <li key={point} className="flex items-start gap-4 rounded-dr-lg border border-dr-border bg-dr-surface p-4">
                <span className="flex size-10 shrink-0 items-center justify-center rounded-dr-md bg-dr-info-bg text-dr-info">
                  <Icon name="shieldCheck" size={20} />
                </span>
                <span className="pt-2 text-[0.9375rem] leading-6 font-medium">{point}</span>
              </li>
            ))}
          </ul>
        </Container>
      </Section>

      {/* 7. Founding customer CTA */}
      <section aria-labelledby="founding-heading" className="pb-16 tablet:pb-20 desktop:pb-24">
        <Container>
          <FoundingCta locale={locale} dict={dict} headingId="founding-heading" />
        </Container>
      </section>

      {/* 8. FAQ */}
      <Section labelledBy="faq-heading" tone="surface">
        <Container>
          <Faq dict={dict} headingId="faq-heading" />
        </Container>
      </Section>
    </PageShell>
  );
}
