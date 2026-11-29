/** Approved responsive review widths (UX spec / F05 criteria): 320, 390, 768, 1440 px. */
export const DOCRELAY_WIDTHS = [320, 390, 768, 1440] as const;

export const docrelayViewports = Object.fromEntries(
  DOCRELAY_WIDTHS.map((width) => [
    `w${width}`,
    { name: `${width}px`, styles: { width: `${width}px`, height: width < 768 ? "844px" : "900px" }, type: width < 768 ? "mobile" : width < 1440 ? "tablet" : "desktop" },
  ]),
);
