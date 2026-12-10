/*
 * Reload-safe retry metadata of a workspace creation (owner decision D-19). Tab-scoped `sessionStorage` only, under one key,
 * holding exactly: the opaque Idempotency-Key, a SHA-256 fingerprint of the logical payload, the user it belongs to and
 * when it was created. Never a name, email, token, cookie or response. The fingerprint is only a retry discriminator — a
 * hash of predictable form values is not anonymous and is neither a credential nor authority: the server's own request
 * fingerprint and authorization decide. A missing or broken storage simply means a new key (the server still prevents a
 * duplicate for a same-key retry within the tab's lifetime of the page).
 */
const STORAGE_KEY = "dr-workspace-create";
/** The replay window (D-8): an older key is spent; a new logical operation needs a new key. */
export const RETRY_WINDOW_MS = 24 * 60 * 60 * 1000;

export interface RetryEntry {
  v: 1;
  user: string;
  key: string;
  fingerprint: string;
  at: number;
}

export interface CreationPayload {
  name: string;
  billingCountry: string;
  locale: string;
  timeZone: string;
}

type Store = Pick<Storage, "getItem" | "setItem" | "removeItem">;

function store(): Store | null {
  try {
    return typeof window === "undefined" ? null : window.sessionStorage;
  } catch {
    return null; // disabled or blocked storage
  }
}

/** SHA-256 (hex) of the canonical payload: NFC-trimmed name, then the codes, in a fixed order. */
export async function fingerprintOf(payload: CreationPayload): Promise<string> {
  const canonical = JSON.stringify([payload.name.normalize("NFC").trim(), payload.billingCountry, payload.locale, payload.timeZone]);
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(canonical));
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, "0")).join("");
}

function read(storage: Store): RetryEntry | null {
  try {
    const raw = storage.getItem(STORAGE_KEY);
    if (raw === null) return null;
    const entry = JSON.parse(raw) as Partial<RetryEntry>;
    return entry.v === 1 && typeof entry.user === "string" && typeof entry.key === "string" && /^[\x21-\x7e]{16,120}$/.test(entry.key)
      && typeof entry.fingerprint === "string" && /^[0-9a-f]{64}$/.test(entry.fingerprint) && typeof entry.at === "number"
      ? (entry as RetryEntry)
      : null;
  } catch {
    return null;
  }
}

/**
 * The key for this logical operation: the stored one when it belongs to this user and this exact payload and is still
 * inside the replay window; otherwise a new one, stored before the request is sent so a reload can reuse it.
 */
export function keyFor(user: string, fingerprint: string, now: number = Date.now(), storage: Store | null = store(), newKey: () => string = () => crypto.randomUUID()): string {
  const entry = storage === null ? null : read(storage);
  if (entry !== null && entry.user === user && entry.fingerprint === fingerprint && now - entry.at < RETRY_WINDOW_MS && now >= entry.at) {
    return entry.key;
  }

  const key = newKey();
  try {
    storage?.setItem(STORAGE_KEY, JSON.stringify({ v: 1, user, key, fingerprint, at: now } satisfies RetryEntry));
  } catch {
    // full or blocked storage: the key lives only for this page
  }
  return key;
}

/** Ends the logical operation: after a confirmed creation, a definitive refusal, "start a new request", a sign-out or a change of user. */
export function forgetRetry(storage: Store | null = store()): void {
  try {
    storage?.removeItem(STORAGE_KEY);
  } catch {
    // nothing to do
  }
}

/** Drops metadata that belongs to another user (an account switch in the same tab). */
export function forgetOtherUsers(user: string, storage: Store | null = store()): void {
  const entry = storage === null ? null : read(storage);
  if (entry !== null && entry.user !== user) forgetRetry(storage);
}
