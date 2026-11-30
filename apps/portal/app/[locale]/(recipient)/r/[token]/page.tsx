import { AccessState } from "../../../../../components/AccessState.tsx";
import type { Locale } from "../../../../../lib/i18n/locales.ts";

/*
 * Recipient link bootstrap (REC-01, SAD §07 grant lifecycle). The opaque token is deliberately NOT
 * read here: it is never rendered, logged, put into links or navigation, and no side effect happens on
 * GET. The exchange (POST /recipient/access/exchange → scoped cookie → token-free /r/request) belongs
 * to A02; until it exists this landing fails closed and shows no collection information.
 */
export const dynamic = "force-dynamic";

export default async function RecipientBootstrap({ params }: { params: Promise<{ locale: string; token: string }> }) {
  const { locale } = await params;
  return <AccessState locale={locale as Locale} surface="recipient" reason="unavailable" />;
}
