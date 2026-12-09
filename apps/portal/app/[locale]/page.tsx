import { EntrySession } from "../../components/EntrySession.tsx";
import { PortalFrame } from "../../components/PortalFrame.tsx";
import { getMessages } from "../../lib/i18n/messages/index.ts";
import { localeParam } from "../../lib/i18n/params.ts";

/*
 * Portal entry (/tr, /en; "/" is negotiated by proxy.ts). Since I02 it links to sign-in, or says the browser is signed
 * in and offers sign-out (components/EntrySession.tsx; workspaces are W01, so there is nothing else to show). The page
 * itself stays static: it must not read cookies on the server (see EntrySession for why).
 */
export default async function PortalEntry({ params }: { params: Promise<{ locale: string }> }) {
  const locale = localeParam((await params).locale);
  return (
    <PortalFrame locale={locale}>
      <EntrySession locale={locale} copy={getMessages(locale).access.entry} />
    </PortalFrame>
  );
}
