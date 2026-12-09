import { notFound } from "next/navigation";
import type { ReactNode } from "react";

import { AccessState } from "../../../../../components/AccessState.tsx";
import { BusinessShell } from "../../../../../components/BusinessShell.tsx";
import { businessNavigation } from "../../../../../lib/guards/navigation.ts";
import { redirectToSignIn } from "../../../../../lib/auth/signInRedirect.ts";
import { requireWorkspaceAccess } from "../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../lib/i18n/params.ts";
import { currentDirectory } from "../../../../../lib/workspaces/server.ts";

/*
 * Business workspace boundary. The route id is only a selector: access comes from the server-side
 * session and live membership (lib/guards; GET /api/v1/workspaces/{id} since W01). Non-members, removed
 * or suspended members and unknown workspaces are an indistinguishable 404; every other failure renders a
 * data-free access state. The switcher lists the caller's directory (a failed read only hides the others).
 * Never cached.
 */
export const dynamic = "force-dynamic";

export default async function WorkspaceLayout({ children, params }: { children: ReactNode; params: Promise<{ locale: string; workspaceId: string }> }) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} />;
  }
  const messages = getMessages(locale);
  const directory = await currentDirectory();
  const entries = directory.status === "ok" ? directory.value.items.map(({ id, name }) => ({ id, name })) : [];
  return (
    <BusinessShell
      locale={locale}
      common={messages.common}
      shell={messages.shell}
      workspace={decision.workspace}
      items={businessNavigation(decision.workspace.role)}
      switcher={{ entries, copy: messages.workspaces.switcher }}
    >
      {children}
    </BusinessShell>
  );
}
