import type { ReactNode } from "react";

import { AccessState } from "../../../../components/AccessState.tsx";
import { OpsFrame } from "../../../../components/OpsFrame.tsx";
import { requireOpsAccess } from "../../../../lib/guards/server.ts";
import type { Locale } from "../../../../lib/i18n/locales.ts";

/*
 * Platform operations area (ADM-01..04). Separate authorization context: a platform session with MFA
 * and ops permissions (platformCookie); a business or recipient session never grants it. Metadata
 * only, no tenant documents or recipient data. Never cached.
 */
export const dynamic = "force-dynamic";

export default async function OpsLayout({ children, params }: { children: ReactNode; params: Promise<{ locale: string }> }) {
  const { locale } = await params;
  const decision = await requireOpsAccess();
  if (decision.kind === "denied") {
    return <AccessState locale={locale as Locale} surface="ops" reason={decision.reason === "not-found" ? "forbidden" : decision.reason} />;
  }
  return <OpsFrame locale={locale as Locale}>{children}</OpsFrame>;
}
