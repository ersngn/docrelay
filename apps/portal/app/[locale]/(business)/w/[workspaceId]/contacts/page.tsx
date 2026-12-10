import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { AccessState } from "../../../../../../components/AccessState.tsx";
import { ContactDirectory } from "../../../../../../components/contacts/ContactDirectory.tsx";
import { redirectToSignIn } from "../../../../../../lib/auth/signInRedirect.ts";
import { canWriteContacts } from "../../../../../../lib/contacts/contactRules.ts";
import { requireWorkspaceAccess } from "../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../lib/i18n/params.ts";

/*
 * BUS-09 contact directory (C01-T02). Re-checks access like every business page: the route id is only a selector, and the
 * role decides which controls are shown (presentation only; the API authorizes every request). The client component is
 * keyed by workspace, so no state, request or result of one workspace survives into another. Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string; workspaceId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).contacts.documentTitle };
}

export default async function ContactsPage({ params }: Props) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}/contacts`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  const messages = getMessages(locale);
  const id = decision.workspace.workspaceId;
  return (
    <ContactDirectory
      key={id}
      locale={locale}
      workspaceId={id}
      canWrite={canWriteContacts(decision.workspace.role)}
      copy={messages.contacts}
      closeLabel={messages.contacts.close}
    />
  );
}
