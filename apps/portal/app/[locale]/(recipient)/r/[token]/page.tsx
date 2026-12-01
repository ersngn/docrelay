import { AccessState } from "../../../../../components/AccessState.tsx";
import { localeParam } from "../../../../../lib/i18n/params.ts";

/*
 * Recipient link bootstrap (REC-01, SAD §07 grant lifecycle). The opaque token is deliberately NOT
 * read here: it is never rendered, logged, put into links or navigation, and no side effect happens on
 * GET. The exchange (POST /recipient/access/exchange → scoped cookie → token-free /r/request) belongs
 * to A02; until it exists this landing fails closed and shows no collection information.
 */
export const dynamic = "force-dynamic";

export default async function RecipientBootstrap({ params }: { params: Promise<{ locale: string; token: string }> }) {
  const { locale: rawLocale } = await params;
  const locale = localeParam(rawLocale);
  return <AccessState locale={locale} surface="recipient" reason="unavailable" />;
}
