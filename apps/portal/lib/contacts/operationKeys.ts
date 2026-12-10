/*
 * Idempotency-Key lifecycle of one open drawer or dialog (C01-T02 D-2). Memory only: payloads are personal data, so no
 * storage. A key belongs to one logical operation, identified by its scope (operation and resource) and the exact payload
 * and precondition. The same key is returned only while that stays identical, so a retry after an ambiguous outcome
 * (network failure, 503, OPERATION_IN_PROGRESS) replays the same operation; any change, a definitive outcome (`settle`)
 * or closing the surface starts a new logical operation with a new key. Keys are never shown, logged or put in a URL.
 */
export class OperationKeys {
  private entry: { scope: string; fingerprint: string; key: string } | null = null;
  private readonly newKey: () => string;

  constructor(newKey: () => string = () => crypto.randomUUID()) {
    this.newKey = newKey;
  }

  keyFor(scope: string, fingerprint: string): string {
    if (this.entry !== null && this.entry.scope === scope && this.entry.fingerprint === fingerprint) return this.entry.key;
    this.entry = { scope, fingerprint, key: this.newKey() };
    return this.entry.key;
  }

  /** The outcome is known (success or a definitive refusal): the next attempt is a new logical operation. */
  settle(): void {
    this.entry = null;
  }
}
