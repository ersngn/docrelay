import { Icon, type IconName } from "./Icon";

const STEP_ICONS: IconName[] = ["send", "upload", "shieldCheck"];

/**
 * The "relay track": three numbered stations joined by a line. Horizontal from 768px, vertical
 * below. Rendered as an ordered list so the sequence is conveyed without the visuals.
 */
export function WorkflowSteps({ steps }: { steps: { title: string; body: string }[] }) {
  return (
    <ol className="relative grid gap-10 tablet:grid-cols-3 tablet:gap-8">
      <span
        aria-hidden="true"
        className="absolute top-6 bottom-6 left-6 w-px bg-dr-border tablet:top-6 tablet:right-[16.66%] tablet:bottom-auto tablet:left-[16.66%] tablet:h-px tablet:w-auto"
      />
      {steps.map((step, i) => (
        <li key={step.title} className="relative grid grid-cols-[3rem_1fr] gap-x-5 tablet:grid-cols-1 tablet:justify-items-center tablet:text-center">
          <span className="relative z-10 flex size-12 items-center justify-center rounded-full border border-dr-border bg-brand-navy text-dr-primary">
            <Icon name={STEP_ICONS[i] ?? "check"} size={22} />
          </span>
          <div className="tablet:mt-6">
            <p className="text-sm font-semibold text-dr-muted tabular-nums">
              <span aria-hidden="true">0{i + 1}</span>
            </p>
            <h3 className="mt-1 text-xl leading-7 font-semibold">{step.title}</h3>
            <p className="mt-2 max-w-[22rem] text-[0.9375rem] leading-6 text-dr-muted">{step.body}</p>
          </div>
        </li>
      ))}
    </ol>
  );
}
