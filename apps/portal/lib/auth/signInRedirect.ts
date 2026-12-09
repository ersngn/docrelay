import { redirect } from "next/navigation";

import type { Locale } from "../i18n/locales.ts";
import { signInUrl } from "./returnTo.ts";
import { currentBusinessSession } from "./session.ts";

/*
 * I02-T03: a business route without a valid session sends the browser to sign-in, carrying the (validated) path
 * to return to. "expired" is only shown when the browser presented a session cookie the API no longer accepts
 * (ended, revoked or idle); a first visit gets the plain sign-in page. Server-only; never returns.
 */
export async function redirectToSignIn(locale: Locale, returnPath: string): Promise<never> {
  const session = await currentBusinessSession();
  const expired = session.status === "signedOut" && session.cookiePresented;
  redirect(signInUrl(locale, returnPath, expired ? "expired" : undefined));
}
