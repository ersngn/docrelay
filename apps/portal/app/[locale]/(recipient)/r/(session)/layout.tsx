import { RecipientShell } from "@docrelay/ui/recipient-shell";
import type { ReactNode } from "react";

import { AccessState } from "../../../../../components/AccessState.tsx";
import { requireRecipientAccess } from "../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../lib/i18n/messages/index.ts";
import { LocaleSwitch } from "../../../../../components/LocaleSwitch.tsx";
import { localeParam } from "../../../../../lib/i18n/params.ts";

/*
 * Recipient session area: every token-free route under /r (the `(session)` group), e.g. /r/request. Uses only the recipient grant
 * (recipientCookie), never a business session. The organisation name appears only after the grant is
 * verified. Never cached.
 */
export const dynamic = "force-dynamic";

export default async function RecipientLayout({ children, params }: { children: ReactNode; params: Promise<{ locale: string }> }) {
  const { locale: rawLocale } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireRecipientAccess();
  if (decision.kind === "denied") {
    return <AccessState locale={locale} surface="recipient" reason={decision.reason === "not-found" ? "expired" : decision.reason} />;
  }
  const copy = getMessages(locale).common;
  return (
    <RecipientShell
      skipLinkLabel={copy.skip}
      productLabel={copy.recipientProduct}
      organizationName={decision.grant.organizationName}
      footer={copy.recipientFooter}
      headerContent={<LocaleSwitch locale={locale} />}
    >
      {children}
    </RecipientShell>
  );
}
