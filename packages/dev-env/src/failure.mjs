/** An expected reason to stop, with what to do about it. Its text is shown; it never contains a secret. */
export class Stop extends Error {
  constructor(message, fix, log) { super(message); this.fix = fix; this.log = log; }
}
/** The developer asked to stop while something was still starting. */
export class Interrupted extends Error {}
