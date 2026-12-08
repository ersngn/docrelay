"use client";

import { Button } from "@docrelay/ui/button";
import { Languages } from "lucide-react";
import { usePathname } from "next/navigation";
import { createContext, useContext, useId } from "react";

import { LOCALE_COOKIE, LOCALE_NAME, otherLocale, type Locale } from "../lib/i18n/locales.ts";
import { common } from "../lib/i18n/messages/common.ts";
import { localeSwitchPath, localeSwitchUrl } from "../lib/i18n/switch.ts";

const ONE_YEAR = 60 * 60 * 24 * 365;

/**
 * A URL fragment (without "#") that the page holds in memory and that must survive a language switch:
 * the verification page's link token. Null everywhere else.
 */
export const LocaleSwitchFragmentContext = createContext<string | null>(null);

/*
 * Language switch (TR ⇄ EN). A button, not a link: no route data (workspace id, recipient token,
 * query) is ever written into the markup or prefetched. On activation it stores the preference
 * cookie and loads the same route under the other locale prefix (query and hash only outside recipient routes); that route re-runs every guard, so
 * switching never grants access and changes no tenant, billing or session state. Not rendered on
 * routes without a safe target (recipient token routes, see lib/i18n/switch.ts).
 */
export function LocaleSwitch({ locale }: { locale: Locale }) {
  const target = otherLocale(locale);
  const pathname = usePathname();
  const descriptionId = useId();
  const carriedFragment = useContext(LocaleSwitchFragmentContext);
  if (localeSwitchPath(pathname, target) === null) return null;

  function onSwitch() {
    const url = localeSwitchUrl(window.location, target, carriedFragment ?? undefined);
    if (url === null) return;
    const secure = window.location.protocol === "https:" ? "; Secure" : "";
    document.cookie = `${LOCALE_COOKIE}=${target}; Path=/; Max-Age=${ONE_YEAR}; SameSite=Lax${secure}`;
    window.location.assign(url);
  }

  return (
    <Button
      type="button"
      intent="ghost"
      size="sm"
      iconStart={<Languages aria-hidden="true" />}
      lang={target}
      data-locale-switch={target}
      aria-describedby={descriptionId}
      onClick={onSwitch}
    >
      {LOCALE_NAME[target]}
      <span id={descriptionId} hidden>
        {common[target].switchTo}
      </span>
    </Button>
  );
}
