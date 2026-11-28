import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { isLocale } from "../../lib/routes.ts";
import { pageMetadata } from "../../lib/seo.ts";
import { HomeView } from "../../views/HomeView";

export async function generateMetadata({ params }: PageProps<"/[locale]">): Promise<Metadata> {
  const { locale } = await params;
  return isLocale(locale) ? pageMetadata(locale, "home") : {};
}

export default async function HomePage({ params }: PageProps<"/[locale]">) {
  const { locale } = await params;
  if (!isLocale(locale)) notFound();
  return <HomeView locale={locale} />;
}
