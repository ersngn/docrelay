import { requireRecipientAccess } from "../../../../../lib/guards/server.ts";
import type { Locale } from "../../../../../lib/i18n/locales.ts";
import { shellCopy } from "../../../../../lib/i18n/shell-copy.ts";

/* Placeholder checklist (REC-02 is a later story). Re-checks the grant: pages render in parallel with layouts. */
export const dynamic = "force-dynamic";

export default async function RecipientRequest({ params }: { params: Promise<{ locale: string }> }) {
  const { locale } = await params;
  if ((await requireRecipientAccess()).kind !== "allowed") return null;
  const copy = shellCopy(locale as Locale);
  return (
    <>
      <h1 className="type-page">{copy.placeholder.recipientTitle}</h1>
      <p className="mt-2 type-body text-dr-muted">{copy.placeholder.recipientBody}</p>
    </>
  );
}
