import type { Metadata } from "next";
import { redirect } from "next/navigation";

import { AuthFrame } from "../../../../components/auth/AuthFrame.tsx";
import { SignInForm } from "../../../../components/auth/SignInForm.tsx";
import { signInDestination } from "../../../../lib/auth/returnTo.ts";
import { currentBusinessSession } from "../../../../lib/auth/session.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";

/*
 * AUTH-01 sign-in (/tr/login, /en/login; I02-T02). `returnTo` is validated here (lib/auth/returnTo.ts) and only the
 * result reaches the browser; `reason` selects a notice and nothing else. A browser that already has a valid session
 * goes straight to the destination. Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).auth.signIn.documentTitle };
}

export default async function SignInPage({ params, searchParams }: Props) {
  const locale = localeParam((await params).locale);
  const query = await searchParams;
  const destination = signInDestination(query.returnTo, locale);
  if ((await currentBusinessSession()).status === "signedIn") redirect(destination);

  const reason = query.reason === "expired" || query.reason === "signedOut" ? query.reason : null;
  const { auth } = getMessages(locale);
  return (
    <AuthFrame locale={locale}>
      <SignInForm
        locale={locale}
        copy={{ signIn: auth.signIn, secondFactor: auth.secondFactor, fieldError: auth.fieldError, formError: auth.formError }}
        destination={destination}
        notice={reason}
        signUpHref={`/${locale}/signup`}
      />
    </AuthFrame>
  );
}
