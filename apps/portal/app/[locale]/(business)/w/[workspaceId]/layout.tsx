import { notFound } from "next/navigation";
import type { ReactNode } from "react";

import { AccessState } from "../../../../../components/AccessState.tsx";
import { BusinessShell } from "../../../../../components/BusinessShell.tsx";
import { businessNavigation } from "../../../../../lib/guards/navigation.ts";
import { requireWorkspaceAccess } from "../../../../../lib/guards/server.ts";
import type { Locale } from "../../../../../lib/i18n/locales.ts";

/*
 * Business workspace boundary. The route id is only a selector: access comes from the server-side
 * session and live membership (lib/guards). Non-members and unknown workspaces are an
 * indistinguishable 404; every other failure renders a data-free access state. Never cached.
 */
export const dynamic = "force-dynamic";

export default async function WorkspaceLayout({ children, params }: { children: ReactNode; params: Promise<{ locale: string; workspaceId: string }> }) {
  const { locale, workspaceId } = await params;
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    return <AccessState locale={locale as Locale} surface="business" reason={decision.reason} />;
  }
  return (
    <BusinessShell locale={locale as Locale} workspace={decision.workspace} items={businessNavigation(decision.workspace.role)}>
      {children}
    </BusinessShell>
  );
}
