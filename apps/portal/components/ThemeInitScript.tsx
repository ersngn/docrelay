/*
 * The before-first-paint theme script (public/theme-init.js; W01 D-14) for every document the portal renders: the [locale]
 * root layout, app/global-not-found.tsx and app/global-error.tsx. Same-origin and synchronous on purpose: it must run before
 * the body paints to avoid a light/dark flash, and it is a file rather than inline code, so a future CSP can allow it with
 * `script-src 'self'` (Next.js's own inline scripts still need G01-T02's nonces or hashes). Its <html> attribute changes are the only reason the root elements carry
 * suppressHydrationWarning (that attribute applies to the element itself, not to its children).
 */
export function ThemeInitScript() {
  // eslint-disable-next-line @next/next/no-sync-scripts -- intentionally render-blocking; see above
  return <script src="/theme-init.js" />;
}
