import { EmptyState } from "@docrelay/ui/empty-state";
import { PageHeader } from "@docrelay/ui/page-header";

import { requireWorkspaceAccess } from "../../../../../lib/guards/server.ts";
import type { Locale } from "../../../../../lib/i18n/locales.ts";
import { shellCopy } from "../../../../../lib/i18n/shell-copy.ts";

/* Placeholder workspace home (BUS-01 Dashboard is a later story). Re-checks access: pages render in parallel with layouts. */
export const dynamic = "force-dynamic";

export default async function WorkspaceHome({ params }: { params: Promise<{ locale: string; workspaceId: string }> }) {
  const { locale, workspaceId } = await params;
  if ((await requireWorkspaceAccess(workspaceId)).kind !== "allowed") return null;
  const copy = shellCopy(locale as Locale);
  return (
    <>
      <PageHeader title={copy.placeholder.workspaceTitle} />
      <EmptyState variant="first-use" title={copy.placeholder.workspaceTitle} description={copy.placeholder.workspaceBody} headingLevel={2} />
    </>
  );
}
