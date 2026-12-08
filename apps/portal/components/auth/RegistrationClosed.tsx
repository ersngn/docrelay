import { EmptyState } from "@docrelay/ui/empty-state";

import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";

/* Shown instead of the forms while registration is not configured (default closed; ADR-015 Amendment A5). */
export function RegistrationClosed({ copy }: { copy: AuthMessages["closed"] }) {
  return <EmptyState variant="first-use" title={copy.title} description={copy.body} headingLevel={1} />;
}
