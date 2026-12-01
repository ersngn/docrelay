import { EmptyState } from "@docrelay/ui/empty-state";
import { ErrorState } from "@docrelay/ui/error-state";

import type { DenialReason } from "../lib/guards/types.ts";
import type { Locale } from "../lib/i18n/locales.ts";
import { getMessages } from "../lib/i18n/messages/index.ts";
import { PortalFrame } from "./PortalFrame.tsx";

/*
 * Safe denied/unavailable screen (expected authorization outcomes, rendered, never thrown). Renders no
 * navigation, no workspace, organisation or recipient data and no identifiers: only a generic,
 * localized message (UX §09). `not-found` never reaches this component; it becomes an
 * indistinguishable 404. Unexpected runtime exceptions are handled by the error boundaries instead.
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
  const { title, body } = getMessages(locale).access.denied[surface][reason];
  const state =
    reason === "unavailable" ? (
      <ErrorState variant="error" title={title} description={body} headingLevel={1} />
    ) : (
      <EmptyState variant="no-access" title={title} description={body} headingLevel={1} />
    );
  const panel = <div data-access-state={reason}>{state}</div>;
  if (embedded) return panel;
  return (
    <PortalFrame locale={locale} surface={surface}>
      {panel}
    </PortalFrame>
  );
}
