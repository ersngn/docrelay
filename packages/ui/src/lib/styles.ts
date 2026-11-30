/** Shared class fragments. Values come only from @docrelay/design-tokens (dr-* utilities). */

/** Visible keyboard focus: 2 px ring + 2 px offset in the focus token (UI_Design_System.md §03). */
export const focusRing = "focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus";

/** Same ring for elements that receive focus programmatically (e.g. dialog content, skip targets). */
export const focusRingWithin = "focus-within:outline-2 focus-within:outline-offset-2 focus-within:outline-dr-focus";

/** Token motion; zeroed by tokens.css under prefers-reduced-motion. */
export const transition = "transition-colors duration-(--dr-motion-fast)";

/** Mobile hit area ≥ 44 px below the tablet breakpoint (UI_Design_System.md §03, UX §08). */
export const mobileHitArea = "max-tablet:min-h-11";

/** Visible but readable disabled state (disabled tokens), never colour-only meaning. */
export const disabledControl = "disabled:cursor-not-allowed disabled:bg-dr-disabled-bg disabled:text-dr-disabled-text";

/**
 * Text-entry controls: the `control` token is the visible boundary (UI_Design_System.md §02: border
 * is for separators only). 16 px text below tablet prevents iOS focus zoom; 14 px (body) above.
 */
export const inputBase =
  "w-full min-w-0 rounded-dr-md border border-dr-control bg-dr-surface px-3 py-2 text-dr-text text-base/6 tablet:type-body placeholder:text-dr-muted " +
  "aria-invalid:border-dr-error read-only:bg-dr-subtle disabled:cursor-not-allowed disabled:border-dr-disabled-bg disabled:bg-dr-disabled-bg disabled:text-dr-disabled-text " +
  focusRing;
