import type { ReactNode } from "react";

export function Container({ children, className = "" }: { children: ReactNode; className?: string }) {
  return <div className={`mx-auto w-full max-w-[75rem] px-4 tablet:px-6 desktop:px-8 ${className}`}>{children}</div>;
}

export function Eyebrow({ children, className = "" }: { children: ReactNode; className?: string }) {
  return (
    <p className={`text-[0.8125rem] font-semibold tracking-[0.08em] text-dr-primary uppercase ${className}`}>
      {children}
    </p>
  );
}

export function SectionHeading({
  id,
  eyebrow,
  heading,
  lead,
  align = "start",
  className = "",
}: {
  id: string;
  eyebrow?: string;
  heading: string;
  lead?: string;
  align?: "start" | "center";
  className?: string;
}) {
  const centered = align === "center" ? "mx-auto text-center" : "";
  return (
    <div className={`max-w-[46rem] ${centered} ${className}`}>
      {eyebrow ? <Eyebrow className="mb-3">{eyebrow}</Eyebrow> : null}
      <h2 id={id} className="text-h2">
        {heading}
      </h2>
      {lead ? <p className="text-lead mt-4 text-dr-muted">{lead}</p> : null}
    </div>
  );
}

/** A full-width page section labelled by its heading. */
export function Section({
  labelledBy,
  children,
  className = "",
  tone = "canvas",
}: {
  labelledBy: string;
  children: ReactNode;
  className?: string;
  tone?: "canvas" | "surface" | "navy";
}) {
  const toneClass = tone === "surface" ? "bg-dr-surface" : tone === "navy" ? "band-navy" : "";
  return (
    <section
      aria-labelledby={labelledBy}
      data-theme={tone === "navy" ? "dark" : undefined}
      className={`py-16 tablet:py-20 desktop:py-24 ${toneClass} ${className}`}
    >
      {children}
    </section>
  );
}
