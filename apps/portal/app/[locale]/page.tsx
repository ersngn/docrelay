import { EmptyState } from "@docrelay/ui/empty-state";

import { PortalFrame } from "../../components/PortalFrame.tsx";
import { getMessages } from "../../lib/i18n/messages/index.ts";
import { localeParam } from "../../lib/i18n/params.ts";

/*
 * Portal entry (/tr, /en; "/" is negotiated by proxy.ts). Sign-in (AUTH-01) is a later story, so this
 * page states that honestly and links nowhere that does not exist yet.
 */
export default async function PortalEntry({ params }: { params: Promise<{ locale: string }> }) {
  const locale = localeParam((await params).locale);
  const { entry } = getMessages(locale).access;
  return (
    <PortalFrame locale={locale}>
      <EmptyState variant="first-use" title={entry.title} description={entry.body} headingLevel={1} />
    </PortalFrame>
  );
}
