/*
 * Theme preference (W01 owner decision D-14; F05 follow-up): Light, Dark or System (the default). A browser preference
 * only — a first-party `dr-theme` cookie holding exactly "light" or "dark" (absent means System), never tied to an account,
 * a session or a workspace. public/theme-init.js applies it before first paint; ThemeSelector changes it.
 */
export const THEME_COOKIE = "dr-theme";

export type ThemePreference = "light" | "dark" | "system";

export const THEME_PREFERENCES: readonly ThemePreference[] = ["light", "dark", "system"];

const ONE_YEAR_SECONDS = 365 * 24 * 60 * 60;

/** The stored preference; anything but exactly "light" or "dark" is System. */
export function parseThemeCookie(cookieHeader: string): ThemePreference {
  const match = /(?:^|;\s*)dr-theme=([^;]*)/.exec(cookieHeader);
  return match?.[1] === "light" || match?.[1] === "dark" ? match[1] : "system";
}

/** The Set-Cookie value for a preference: System removes the cookie. */
export function themeCookie(preference: ThemePreference, secure: boolean): string {
  const attributes = `Path=/; SameSite=Lax${secure ? "; Secure" : ""}`;
  return preference === "system" ? `${THEME_COOKIE}=; Max-Age=0; ${attributes}` : `${THEME_COOKIE}=${preference}; Max-Age=${ONE_YEAR_SECONDS}; ${attributes}`;
}

/** The token set to render: an explicit choice, or the operating system's scheme for System. */
export function resolvedTheme(preference: ThemePreference, systemPrefersDark: boolean): "light" | "dark" {
  return preference === "system" ? (systemPrefersDark ? "dark" : "light") : preference;
}

const CHANGE_EVENT = "dr-theme-change";
const SYSTEM_DARK = "(prefers-color-scheme: dark)";

function systemPrefersDark(): boolean {
  return typeof window.matchMedia === "function" && window.matchMedia(SYSTEM_DARK).matches;
}

/** Applies a preference to the document (the same rule as public/theme-init.js). Browser only. */
export function applyTheme(preference: ThemePreference): void {
  const root = document.documentElement;
  root.setAttribute("data-theme", resolvedTheme(preference, systemPrefersDark()));
  root.setAttribute("data-theme-preference", preference);
}

/** Stores and applies the user's choice, and tells every selector on the page. Browser only. */
export function chooseTheme(preference: ThemePreference): void {
  document.cookie = themeCookie(preference, window.location.protocol === "https:");
  applyTheme(preference);
  window.dispatchEvent(new Event(CHANGE_EVENT));
}

/** The stored preference as an external store (useSyncExternalStore); the server and the first render read System. */
export const themeStore = {
  subscribe(onChange: () => void): () => void {
    window.addEventListener(CHANGE_EVENT, onChange);
    return () => window.removeEventListener(CHANGE_EVENT, onChange);
  },
  read: (): ThemePreference => parseThemeCookie(document.cookie),
  readOnServer: (): ThemePreference => "system",
};

/** While System is selected, follow operating-system changes live; returns the unsubscribe. Browser only. */
export function followSystemTheme(): () => void {
  if (typeof window.matchMedia !== "function") return () => undefined;
  const media = window.matchMedia(SYSTEM_DARK);
  const follow = () => {
    if (parseThemeCookie(document.cookie) === "system") applyTheme("system");
  };
  media.addEventListener("change", follow);
  return () => media.removeEventListener("change", follow);
}
