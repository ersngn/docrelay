import { EmptyState } from "@docrelay/ui/empty-state";
import { PageHeader } from "@docrelay/ui/page-header";

import { AccessState } from "../../../../components/AccessState.tsx";
import { requireOpsAccess } from "../../../../lib/guards/server.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";

/* Placeholder ops overview (ADM-01 dashboard is a later story). Re-checks access: pages render in parallel with layouts. */
export const dynamic = "force-dynamic";

export default async function OpsHome({ params }: { params: Promise<{ locale: string }> }) {
  const { locale: rawLocale } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireOpsAccess();
  if (decision.kind === "denied") {
    return <AccessState locale={locale} surface="ops" reason={decision.reason === "not-found" ? "forbidden" : decision.reason} embedded />;
  }
  const copy = getMessages(locale).access;
  return (
    <>
      <PageHeader title={copy.placeholder.opsTitle} />
      <EmptyState variant="no-results" title={copy.placeholder.opsTitle} description={copy.placeholder.opsBody} headingLevel={2} />
    </>
  );
}
