import { RecipientShell } from "@docrelay/ui/recipient-shell";
import type { ReactNode } from "react";

import { AccessState } from "../../../../../components/AccessState.tsx";
import { requireRecipientAccess } from "../../../../../lib/guards/server.ts";
import type { Locale } from "../../../../../lib/i18n/locales.ts";
import { shellCopy } from "../../../../../lib/i18n/shell-copy.ts";

/*
 * Recipient session area: every token-free route under /r (the `(session)` group), e.g. /r/request. Uses only the recipient grant
 * (recipientCookie), never a business session. The organisation name appears only after the grant is
 * verified. Never cached.
 */
export const dynamic = "force-dynamic";

export default async function RecipientLayout({ children, params }: { children: ReactNode; params: Promise<{ locale: string }> }) {
  const { locale } = await params;
  const decision = await requireRecipientAccess();
  if (decision.kind === "denied") {
    return <AccessState locale={locale as Locale} surface="recipient" reason={decision.reason === "not-found" ? "expired" : decision.reason} />;
  }
  const copy = shellCopy(locale as Locale);
  return (
    <RecipientShell skipLinkLabel={copy.skip} productLabel={copy.recipientProduct} organizationName={decision.grant.organizationName} footer={copy.recipientFooter}>
      {children}
    </RecipientShell>
  );
}
