import { EmptyState } from "@docrelay/ui/empty-state";
import { PageHeader } from "@docrelay/ui/page-header";

import { requireOpsAccess } from "../../../../lib/guards/server.ts";
import type { Locale } from "../../../../lib/i18n/locales.ts";
import { shellCopy } from "../../../../lib/i18n/shell-copy.ts";

/* Placeholder ops overview (ADM-01 dashboard is a later story). Re-checks access: pages render in parallel with layouts. */
export const dynamic = "force-dynamic";

export default async function OpsHome({ params }: { params: Promise<{ locale: string }> }) {
  const { locale } = await params;
  if ((await requireOpsAccess()).kind !== "allowed") return null;
  const copy = shellCopy(locale as Locale);
  return (
    <>
      <PageHeader title={copy.placeholder.opsTitle} />
      <EmptyState variant="no-results" title={copy.placeholder.opsTitle} description={copy.placeholder.opsBody} headingLevel={2} />
    </>
  );
}
