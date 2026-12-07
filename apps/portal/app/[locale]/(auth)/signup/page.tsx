import type { Metadata } from "next";

import { AuthFrame } from "../../../../components/auth/AuthFrame.tsx";
import { RegistrationClosed } from "../../../../components/auth/RegistrationClosed.tsx";
import { SignupForm } from "../../../../components/auth/SignupForm.tsx";
import { readRegistrationConfig } from "../../../../lib/auth/registrationConfig.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";

/*
 * AUTH-02 registration (/tr/signup, /en/signup). The configuration is read per request (one build for every
 * environment); without it the page says that registration is not open.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).auth.signup.documentTitle };
}

export default async function SignupPage({ params }: Props) {
  const locale = localeParam((await params).locale);
  const { auth, common } = getMessages(locale);
  const config = readRegistrationConfig(locale);
  return (
    <AuthFrame locale={locale}>
      {config.open ? (
        <SignupForm
          locale={locale}
          copy={{ signup: auth.signup, acknowledgement: auth.acknowledgement, fieldError: auth.fieldError, formError: auth.formError }}
          privacyNoticeUrl={config.privacyNoticeUrl}
          // Sign-in (AUTH-01) is a later story; the portal entry says so honestly.
          signInHref={`/${locale}`}
          newTabLabel={common.newTab}
        />
      ) : (
        <RegistrationClosed copy={auth.closed} />
      )}
    </AuthFrame>
  );
}
