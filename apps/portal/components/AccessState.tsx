import { ErrorState } from "@docrelay/ui/error-state";
import { EmptyState } from "@docrelay/ui/empty-state";
import { RecipientShell } from "@docrelay/ui/recipient-shell";
import { SkipLink } from "@docrelay/ui/skip-link";

import type { DenialReason } from "../lib/guards/types.ts";
import type { Locale } from "../lib/i18n/locales.ts";
import { shellCopy } from "../lib/i18n/shell-copy.ts";

/*
 * Safe denied/unavailable screen. Renders no navigation, no workspace, organisation or recipient data
 * and no identifiers: only a generic, localized message (UX §09). `not-found` never reaches this
 * component; it becomes an indistinguishable 404.
 */
export function AccessState({
  locale,
  surface,
  reason,
  embedded = false,
}: {
  locale: Locale;
  surface: "business" | "recipient" | "ops";
  reason: Exclude<DenialReason, "not-found">;
  /** Page-level denial inside an existing frame: only the state panel, no second banner or main. */
  embedded?: boolean;
}) {
  const copy = shellCopy(locale);
  const { title, body } = copy.denied[surface][reason];
  const state =
    reason === "unavailable" ? (
      <ErrorState variant="error" title={title} description={body} headingLevel={1} />
    ) : (
      <EmptyState variant="no-access" title={title} description={body} headingLevel={1} />
    );

  if (embedded) return <div data-access-state={reason}>{state}</div>;
  if (surface === "recipient") {
    return (
      <RecipientShell skipLinkLabel={copy.skip} productLabel={copy.recipientProduct} footer={copy.recipientFooter}>
        <div data-access-state={reason}>{state}</div>
      </RecipientShell>
    );
  }
  return (
    <div className="flex min-h-dvh flex-col bg-dr-canvas text-dr-text">
      <SkipLink href="#main-content">{copy.skip}</SkipLink>
      <header className="flex min-h-16 items-center border-b border-dr-border bg-dr-surface px-4 tablet:px-6">
        <span className="type-section">{copy.brand}</span>
      </header>
      <main id="main-content" tabIndex={-1} className="mx-auto w-full max-w-[40rem] flex-1 px-4 py-10 focus:outline-none">
        <div data-access-state={reason}>{state}</div>
      </main>
    </div>
  );
}
