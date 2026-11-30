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
