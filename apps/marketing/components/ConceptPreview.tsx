import type { Dictionary } from "../content/index.ts";
import { Icon } from "./Icon";
import { StatusBadge, isPreviewStatus } from "./StatusBadge";

/** Visible, non-dismissable label: concept previews are never presented as a working product. */
export function ConceptLabel({ text }: { text: string }) {
  return (
    <p className="inline-flex items-center gap-1.5 rounded-dr-full border border-dr-border bg-dr-surface px-3 py-1 text-xs leading-5 font-semibold text-dr-muted">
      <Icon name="info" size={14} />
      {text}
    </p>
  );
}

/**
 * Team-side concept of a single request (Collection) with per-item statuses. Built in HTML rather
 * than as an image so it stays accessible, translatable and obviously illustrative.
 */
export function ConceptPreview({ dict }: { dict: Dictionary }) {
  const p = dict.preview;
  const accepted = p.items.filter((i) => i.status === "accepted").length;
  return (
    <figure className="stage-grid relative rounded-dr-xl p-4 pt-14 tablet:p-8 tablet:pt-16">
      <figcaption className="absolute top-4 left-4 tablet:top-5 tablet:left-8">
        <ConceptLabel text={dict.common.conceptLabel} />
        <span className="sr-only">{dict.home.preview.note}</span>
      </figcaption>

      <div className="overflow-hidden rounded-dr-lg bg-dr-surface text-dr-text shadow-[0_24px_48px_-24px_var(--dr-overlay)]">
        <div className="flex items-center justify-between gap-3 border-b border-dr-border px-4 py-3 tablet:px-5">
          <span className="inline-flex items-center gap-2 text-xs font-semibold tracking-[0.06em] text-dr-muted uppercase">
            <Icon name="layers" size={16} />
            {p.windowTitle}
          </span>
          <span className="inline-flex items-center gap-1 rounded-dr-full bg-dr-warning-bg px-2 py-0.5 text-xs leading-5 font-semibold text-dr-warning">
            <Icon name="clock" size={14} />
            {p.due}
          </span>
        </div>

        <div className="px-4 pt-4 pb-3 tablet:px-5">
          <p className="text-lg leading-6 font-semibold tracking-[-0.01em]">
            {p.title}
          </p>
          <p className="mt-1 text-sm text-dr-muted">
            {p.recipientLabel}: {p.recipient}
          </p>
          <div className="mt-4" aria-hidden="true">
            <div className="flex gap-1">
              {p.items.map((item, i) => (
                <span
                  key={i}
                  className={`h-1.5 flex-1 rounded-full ${item.status === "accepted" ? "bg-dr-success" : "bg-dr-disabled-bg"}`}
                />
              ))}
            </div>
          </div>
          <p className="mt-2 text-xs font-medium text-dr-muted tabular-nums" data-accepted={accepted}>
            {p.progress}
          </p>
        </div>

        <ul className="divide-y divide-dr-border border-t border-dr-border">
          {p.items.map((item) => (
            <li key={item.name} className="flex flex-col gap-1.5 px-4 py-3 tablet:flex-row tablet:items-center tablet:justify-between tablet:gap-4 tablet:px-5">
              <div className="flex min-w-0 items-start gap-3">
                <Icon name="file" size={18} className="mt-0.5 shrink-0 text-dr-control" />
                <div className="min-w-0">
                  <p className="text-sm leading-5 font-medium">{item.name}</p>
                  <p className="text-xs leading-4 text-dr-muted">{item.note}</p>
                </div>
              </div>
              {isPreviewStatus(item.status) ? (
                <span className="pl-[30px] tablet:pl-0">
                  <StatusBadge status={item.status} label={p.statuses[item.status]} />
                </span>
              ) : null}
            </li>
          ))}
        </ul>

        <div className="flex items-center gap-2 border-t border-dr-border bg-dr-subtle px-4 py-3 text-xs leading-4 text-dr-muted tablet:px-5">
          <Icon name="bell" size={16} className="shrink-0 text-dr-primary" />
          {p.reminder}
        </div>
      </div>
    </figure>
  );
}

/** Recipient-side concept on a phone: what someone sees when they open their personal link. */
export function RecipientConcept({ dict }: { dict: Dictionary }) {
  const p = dict.preview;
  return (
    <div className="mx-auto w-full max-w-[20rem]" aria-hidden="true">
      <div className="rounded-[2.25rem] bg-brand-navy p-2.5 shadow-[0_32px_64px_-32px_color-mix(in_srgb,var(--dr-brand-navy)_60%,transparent)]">
        <div className="overflow-hidden rounded-[1.75rem] bg-dr-canvas">
          <div className="flex items-center gap-2 bg-dr-surface px-4 pt-5 pb-3">
            <span className="flex size-7 items-center justify-center rounded-dr-md bg-dr-subtle text-dr-primary">
              <Icon name="layers" size={16} />
            </span>
            <span className="min-w-0">
              <span className="block truncate text-[0.8125rem] font-semibold text-dr-text">{p.recipient}</span>
              <span className="block text-[0.6875rem] text-dr-muted">{p.due}</span>
            </span>
          </div>
          <ul className="space-y-2 p-3">
            {p.items.map((item) => (
              <li key={item.name} className="rounded-dr-lg border border-dr-border bg-dr-surface p-3">
                <p className="text-[0.8125rem] leading-5 font-medium text-dr-text">{item.name}</p>
                <div className="mt-2 flex items-center justify-between gap-2">
                  {isPreviewStatus(item.status) ? <StatusBadge status={item.status} label={p.statuses[item.status]} /> : null}
                  {item.status === "rejected" || item.status === "pending" ? (
                    <span className="inline-flex size-8 items-center justify-center rounded-dr-md bg-dr-primary text-dr-on-primary">
                      <Icon name="upload" size={16} />
                    </span>
                  ) : null}
                </div>
                {item.status === "rejected" ? <p className="mt-2 text-[0.6875rem] leading-4 text-dr-error">{item.note}</p> : null}
              </li>
            ))}
          </ul>
        </div>
      </div>
    </div>
  );
}
