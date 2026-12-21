import type { Locale } from "../locales.ts";
import { access } from "./access.ts";
import { account } from "./account.ts";
import { activity } from "./activity.ts";
import { auth } from "./auth.ts";
import { billing } from "./billing.ts";
import { common } from "./common.ts";
import { contacts } from "./contacts.ts";
import { errors } from "./errors.ts";
import { settings } from "./settings.ts";
import { shell } from "./shell.ts";
import { templates } from "./templates.ts";
import { workspaces } from "./workspaces.ts";

/*
 * The portal's single translation catalog (resource keys, UX §09 "UI metinleri resource key ile
 * tutulur"). Each namespace module holds TR and EN with one shared type, so a missing key is a type
 * error and test/i18n.test.ts checks parity at runtime. Server Components use getMessages(); Client
 * Components get only the labels they need as props (or import the small `common`/`errors`
 * namespaces), so the full catalog is never shipped to the browser. Business-authored content is
 * never passed through this catalog and is never translated.
 */
export const CATALOG = { common, shell, access, errors, auth, account, workspaces, contacts, templates, settings, billing, activity } as const;

export type Messages = { [K in keyof typeof CATALOG]: (typeof CATALOG)[K][Locale] };

export function getMessages(locale: Locale): Messages {
  return { common: common[locale], shell: shell[locale], access: access[locale], errors: errors[locale], auth: auth[locale], account: account[locale], workspaces: workspaces[locale], contacts: contacts[locale], templates: templates[locale], settings: settings[locale], billing: billing[locale], activity: activity[locale] };
}
