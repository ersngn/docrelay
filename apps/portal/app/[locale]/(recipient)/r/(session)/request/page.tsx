import { AccessState } from "../../../../../../components/AccessState.tsx";
import { requireRecipientAccess } from "../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../lib/i18n/params.ts";

/* Placeholder checklist (REC-02 is a later story). Re-checks the grant: pages render in parallel with layouts. */
export const dynamic = "force-dynamic";

export default async function RecipientRequest({ params }: { params: Promise<{ locale: string }> }) {
  const { locale: rawLocale } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireRecipientAccess();
  if (decision.kind === "denied") {
    return <AccessState locale={locale} surface="recipient" reason={decision.reason === "not-found" ? "expired" : decision.reason} embedded />;
  }
  const copy = getMessages(locale).access;
  return (
    <>
      <h1 className="type-page">{copy.placeholder.recipientTitle}</h1>
      <p className="mt-2 type-body text-dr-muted">{copy.placeholder.recipientBody}</p>
    </>
  );
}
