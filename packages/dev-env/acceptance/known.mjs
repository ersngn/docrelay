// The one known failure this suite accepts, recorded as "not met" and never as passed: PORTAL-FIX-01. The Portal's own rewrite of an
// unsupported language fails behind every HTTPS edge, also on main without this package. Remove this file together with that defect.
const REWRITE_FAILED = /Failed to proxy https:\/\/localhost:\d+\/unsupported-locale Error: write EPROTO [^\n]*wrong version number/g;
export const countRewriteFailures = (log) => [...log.matchAll(REWRITE_FAILED)].length;

/** "met", "known defect", or "failed". `added` is the text the Portal logged for exactly this request. */
export function judgeUnsupportedLocale({ path, status, lang, added }) {
  if (status === 404 && ["tr", "en"].includes(lang)) return "met";
  return path === "/de/login" && status === 500 && countRewriteFailures(added) === 1 ? "known defect" : "failed";
}
