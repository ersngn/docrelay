import type { Metadata } from "next";

import { AccountCompletionForm } from "../../../../components/auth/AccountCompletionForm.tsx";
import { AuthFrame } from "../../../../components/auth/AuthFrame.tsx";
import { RegistrationClosed } from "../../../../components/auth/RegistrationClosed.tsx";
import { VerificationLink } from "../../../../components/auth/VerificationLink.tsx";
import { readRegistrationConfig } from "../../../../lib/auth/registrationConfig.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";

/*
 * AUTH-03 account completion (/tr/verify-email#token=…). The server never sees the token: it is in the
 * fragment, and the page reads it in the browser. Rendering this page changes nothing; only the form's POST
 * activates the account.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).auth.completion.documentTitle };
}

export default async function VerifyEmailPage({ params }: Props) {
  const locale = localeParam((await params).locale);
  const { auth, common } = getMessages(locale);
  const config = readRegistrationConfig(locale);
  if (!config.open) {
    // The link is still taken out of the address, and not kept, because it cannot be used now.
    return (
      <VerificationLink closed>
        <AuthFrame locale={locale}>
          <RegistrationClosed copy={auth.closed} />
        </AuthFrame>
      </VerificationLink>
    );
  }
  const documents = {
    termsVersion: config.termsVersion,
    termsUrl: config.termsUrl,
    privacyNoticeUrl: config.privacyNoticeUrl,
    marketingConsentVersion: config.marketingConsentVersion,
  };
  return (
    <VerificationLink>
      <AuthFrame locale={locale}>
        <AccountCompletionForm
          locale={locale}
          copy={{
            completion: auth.completion,
            link: auth.link,
            activated: auth.activated,
            acknowledgement: auth.acknowledgement,
            fieldError: auth.fieldError,
            formError: auth.formError,
          }}
          documents={documents}
          signInHref={`/${locale}/login`}
          newTabLabel={common.newTab}
        />
      </AuthFrame>
    </VerificationLink>
  );
}
