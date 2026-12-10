import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { AccessState } from "../../../../../../../components/AccessState.tsx";
import { ContactDetailView } from "../../../../../../../components/contacts/ContactDetailView.tsx";
import { redirectToSignIn } from "../../../../../../../lib/auth/signInRedirect.ts";
import { canWriteContacts } from "../../../../../../../lib/contacts/contactRules.ts";
import { requireWorkspaceAccess } from "../../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../../lib/i18n/params.ts";

/*
 * BUS-09 contact detail (C01-T02). The contact id is a selector only: the API returns the contact for this caller and
 * this workspace, or 404 — an unknown id, another workspace's contact and a contact the caller can no longer open look the
 * same. A malformed id is a 404 page without any request. Never cached.
 */
export const dynamic = "force-dynamic";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

type Props = { params: Promise<{ locale: string; workspaceId: string; contactId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).contacts.detailDocumentTitle };
}

export default async function ContactPage({ params }: Props) {
  const { locale: rawLocale, workspaceId, contactId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}/contacts/${contactId}`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  if (!UUID.test(contactId)) notFound();
  const messages = getMessages(locale);
  const id = decision.workspace.workspaceId;
  return (
    <ContactDetailView
      key={`${id}/${contactId.toLowerCase()}`}
      locale={locale}
      workspaceId={id}
      contactId={contactId.toLowerCase()}
      canWrite={canWriteContacts(decision.workspace.role)}
      copy={messages.contacts}
      closeLabel={messages.contacts.close}
    />
  );
}
