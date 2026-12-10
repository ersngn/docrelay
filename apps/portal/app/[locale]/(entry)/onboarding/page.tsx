import type { Metadata } from "next";

import { AccessState } from "../../../../components/AccessState.tsx";
import { OnboardingForm } from "../../../../components/workspaces/OnboardingForm.tsx";
import { SignedInFrame } from "../../../../components/workspaces/SignedInFrame.tsx";
import { redirectToSignIn } from "../../../../lib/auth/signInRedirect.ts";
import { currentBusinessSession } from "../../../../lib/auth/session.ts";
import type { Locale } from "../../../../lib/i18n/locales.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";
import { COUNTRY_CODES, TIME_ZONES } from "../../../../lib/workspaces/referenceData.ts";

/*
 * AUTH-04 onboarding (/tr/onboarding, /en/onboarding; W01): create a workspace. Signed-in users only; the API decides
 * everything else (the owner, the currency preview, the slug). Country names are the page language's own (Intl), never a
 * guess of the billing country: no country is pre-selected (D-5). Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).workspaces.onboarding.documentTitle };
}

function countryOptions(locale: Locale) {
  const names = new Intl.DisplayNames([locale], { type: "region" });
  const collator = new Intl.Collator(locale);
  return COUNTRY_CODES.map((code) => ({ value: code, label: names.of(code) ?? code })).sort((a, b) => collator.compare(a.label, b.label));
}

function timeZoneOptions() {
  return TIME_ZONES.map((zone) => ({ value: zone, label: zone.replaceAll("_", " ") }));
}

export default async function OnboardingPage({ params }: Props) {
  const locale = localeParam((await params).locale);
  const session = await currentBusinessSession();
  if (session.status === "signedOut") await redirectToSignIn(locale, `/${locale}/onboarding`);
  if (session.status !== "signedIn") return <AccessState locale={locale} surface="business" reason="unavailable" />;

  const copy = getMessages(locale).workspaces.onboarding;
  return (
    <SignedInFrame locale={locale}>
      <OnboardingForm
        locale={locale}
        userId={session.userId}
        copy={copy}
        countries={countryOptions(locale)}
        timeZones={timeZoneOptions()}
        workspacesHref={`/${locale}/workspaces`}
      />
    </SignedInFrame>
  );
}
