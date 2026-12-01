"use client";

import { useParams } from "next/navigation";

import { ErrorRecovery } from "../../../../../components/ErrorRecovery.tsx";
import { resolveLocale } from "../../../../../lib/i18n/locales.ts";

/*
 * In-shell boundary for business workspace pages: the verified shell (layout) stays, only the page area shows
 * the recovery panel. The thrown value is never rendered or logged.
 */
export default function SurfaceError({ retry }: { error: unknown; retry: () => void }) {
  return <ErrorRecovery locale={resolveLocale(useParams<{ locale?: string }>().locale)} retry={retry} />;
}
