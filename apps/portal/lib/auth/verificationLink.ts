import { TOKEN_MAX_LENGTH, TOKEN_MIN_LENGTH } from "./rules.ts";

/*
 * The verification link is /{locale}/verify-email#token=… (owner decision, I01-T02). The token travels in the
 * fragment, which a browser never sends to a server, a log or a Referer header.
 */
const TOKEN_PARAMETER = "token";
/** Base64url and the separators a token format may use; anything else is not a token this page accepts. */
const TOKEN_SHAPE = /^[A-Za-z0-9._~-]+$/;

/** The token of a link fragment ("#token=…"), or null when it is missing or cannot be a token. */
export function readLinkToken(hash: string): string | null {
  const token = new URLSearchParams(hash.startsWith("#") ? hash.slice(1) : hash).get(TOKEN_PARAMETER);
  if (token === null || token.length < TOKEN_MIN_LENGTH || token.length > TOKEN_MAX_LENGTH || !TOKEN_SHAPE.test(token)) return null;
  return token;
}

/** The fragment (without "#") that carries a token to the same page in another language. */
export function linkFragment(token: string): string {
  return `${TOKEN_PARAMETER}=${token}`;
}
