// Document + arrow concept mark (UI_Design_System §01). The name and mark are provisional and
// not cleared as a trademark; keep them easy to replace.
export function LogoMark({ size = 28 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 32 32" aria-hidden="true" focusable="false">
      <rect x="1" y="1" width="30" height="30" rx="8" fill="var(--dr-brand-relay-blue)" />
      <path d="M10 8.5h7.5l4.5 4.5v10.5H10z" fill="none" stroke="var(--dr-on-primary)" strokeWidth="2" strokeLinejoin="round" />
      <path d="M17.5 8.5V13H22" fill="none" stroke="var(--dr-on-primary)" strokeWidth="2" strokeLinejoin="round" />
      <path d="M13 18.25h6.5m-2.5-2.5 2.5 2.5-2.5 2.5" fill="none" stroke="var(--dr-brand-sky)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

export function Wordmark() {
  return (
    <span className="inline-flex items-center gap-2.5">
      <LogoMark />
      <span className="text-[1.125rem] font-bold tracking-[-0.02em]">DocRelay</span>
    </span>
  );
}
