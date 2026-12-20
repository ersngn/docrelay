import type { Metadata } from "next";

import { AccountSecurity } from "../../../../components/account/AccountSecurity.tsx";
import { AccessState } from "../../../../components/AccessState.tsx";
import { SignedInFrame } from "../../../../components/workspaces/SignedInFrame.tsx";
import { redirectToSignIn } from "../../../../lib/auth/signInRedirect.ts";
import { currentBusinessSession } from "../../../../lib/auth/session.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";

/*
 * BUS-17 account security (/tr/account, /en/account; I04-T02, design note I04 §5.13): the user's two-step verification
 * and sessions, outside any workspace. A session is required (the API verifies it; a missing or ended one goes to
 * sign-in with this page to return to). Never cached (next.config.mjs), and nothing secret is rendered on the server:
 * the authenticator URI and the recovery codes exist only in the browser's component state, after a step-up.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).account.documentTitle };
}

export default async function AccountPage({ params }: Props) {
  const locale = localeParam((await params).locale);
  const path = `/${locale}/account`;
  const session = await currentBusinessSession();
  if (session.status === "signedOut") await redirectToSignIn(locale, path);
  if (session.status !== "signedIn") return <AccessState locale={locale} surface="business" reason="unavailable" />;

  const messages = getMessages(locale);
  const copy = messages.account;
  return (
    <SignedInFrame locale={locale}>
      <div className="flex flex-col gap-6">
        <div className="flex flex-col gap-2">
          <h1 className="type-page">{copy.title}</h1>
          <p className="text-dr-muted">{copy.intro}</p>
        </div>
        <AccountSecurity locale={locale} copy={copy} formError={messages.auth.formError} />
        <a
          href={`/${locale}/workspaces`}
          className="self-start rounded-dr-md font-semibold text-dr-link underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus"
        >
          {copy.back}
        </a>
      </div>
    </SignedInFrame>
  );
}
