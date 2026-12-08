/*
 * The DocRelay mark of the approved design file (frame "Authentication layout", 42 × 42): a rounded
 * Relay Blue square with a document-and-arrow glyph. The geometry is the design's own; only the fill
 * refers to the brand token instead of repeating its value. Decorative next to the written brand name.
 */
export function BrandMark({ size = 42 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 42 42" fill="none" aria-hidden="true" focusable="false" className="shrink-0">
      <path
        d="M32.1562 0H9.84375C4.4072 0 0 4.4072 0 9.84375V32.1562C0 37.5928 4.4072 42 9.84375 42H32.1562C37.5928 42 42 37.5928 42 32.1562V9.84375C42 4.4072 37.5928 0 32.1562 0Z"
        fill="var(--dr-brand-relay-blue)"
      />
      <path
        d="M28.2188 19.0312V15.0938L21.6562 8.53125H11.1562V32.1562H28.2188V24.2812M21.6562 8.53125V15.0938H28.2188M28.2188 19.0312V21.6562M28.2188 19.0312L26.25 17.0625M28.2188 24.2812L30.8438 21.6562L28.2188 19.0312M28.2188 21.6562V24.2812M28.2188 21.6562H17.0625M28.2188 21.6562H30.8438M28.2188 24.2812L26.25 26.25"
        stroke="white"
        strokeWidth="2.29688"
        strokeLinecap="round"
        strokeLinejoin="round"
      />
    </svg>
  );
}
