import type { ReactNode } from "react";

import { AccessState } from "../../../../components/AccessState.tsx";
import { OpsFrame } from "../../../../components/OpsFrame.tsx";
import { requireOpsAccess } from "../../../../lib/guards/server.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";

/*
 * Platform operations area (ADM-01..04). Separate authorization context: a platform session with MFA
 * and ops permissions (platformCookie); a business or recipient session never grants it. Metadata
 * only, no tenant documents or recipient data. Never cached.
 */
export const dynamic = "force-dynamic";

export default async function OpsLayout({ children, params }: { children: ReactNode; params: Promise<{ locale: string }> }) {
  const { locale: rawLocale } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireOpsAccess();
  if (decision.kind === "denied") {
    return <AccessState locale={locale} surface="ops" reason={decision.reason === "not-found" ? "forbidden" : decision.reason} />;
  }
  const messages = getMessages(locale);
  return (
    <OpsFrame locale={locale} common={messages.common} shell={messages.shell}>
      {children}
    </OpsFrame>
  );
}
