/*
 * DocRelay theme before first paint (W01 D-14; F05 follow-up). Loaded synchronously from the portal's own origin in <head>,
 * so no inline script is needed (a future CSP keeps `script-src 'self'` for it). It reads only the non-sensitive `dr-theme`
 * preference cookie (light | dark; absent = system) and the operating system's colour scheme, then sets data-theme on
 * <html>. Any error leaves the default light tokens. It reads and stores nothing else.
 */
(function () {
  try {
    var match = /(?:^|;\s*)dr-theme=(light|dark)(?:;|$)/.exec(document.cookie);
    var preference = match ? match[1] : "system";
    var dark = preference === "dark"
      || (preference === "system" && typeof window.matchMedia === "function" && window.matchMedia("(prefers-color-scheme: dark)").matches);
    document.documentElement.setAttribute("data-theme", dark ? "dark" : "light");
    document.documentElement.setAttribute("data-theme-preference", preference);
  } catch {
    // keep the light default
  }
})();
