import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { isLocale, pageKeyFromSlug, staticPageParams, type Locale, type PageKey } from "../../../lib/routes.ts";
import { pageMetadata } from "../../../lib/seo.ts";
import { EarlyAccessView, FeaturesView, HowItWorksView, SecurityView, UseCasesView } from "../../../views/InnerViews";

// Only the localized slugs are pre-rendered; anything else (e.g. /en/ozellikler) is a 404.
export const dynamicParams = false;

export function generateStaticParams() {
  return staticPageParams();
}

const VIEWS: Record<Exclude<PageKey, "home">, (props: { locale: Locale }) => React.ReactNode> = {
  features: FeaturesView,
  howItWorks: HowItWorksView,
  useCases: UseCasesView,
  security: SecurityView,
  earlyAccess: EarlyAccessView,
};

async function resolve(params: PageProps<"/[locale]/[page]">["params"]) {
  const { locale, page } = await params;
  if (!isLocale(locale)) return undefined;
  const key = pageKeyFromSlug(locale, page);
  return key && key !== "home" ? { locale, key } : undefined;
}

export async function generateMetadata({ params }: PageProps<"/[locale]/[page]">): Promise<Metadata> {
  const r = await resolve(params);
  return r ? pageMetadata(r.locale, r.key) : {};
}

export default async function InnerPage({ params }: PageProps<"/[locale]/[page]">) {
  const r = await resolve(params);
  if (!r) notFound();
  const View = VIEWS[r.key];
  return <View locale={r.locale} />;
}
