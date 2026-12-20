import { cn } from "@docrelay/ui/lib/cn";

import type { BillingMessages } from "../../lib/i18n/messages/billing.ts";
import { fillPercent, type Meter } from "../../lib/billing/usage.ts";

/*
 * The three usage meters (BUS-18 and the home usage card; design §5.9). Each is a `role="meter"` labelled by its dimension,
 * with the value in text next to it and as `aria-valuetext`. Over the limit (only possible within the existing-delivery
 * allowance) is said in text, with an error colour as a second cue; the bar is full. The bar is an SVG drawn from attributes
 * (no inline style), so it stays within a strict style policy. Server-rendered; no client code.
 */
export function UsageMeters({ meters, copy, idPrefix }: { meters: readonly Meter[]; copy: BillingMessages["usage"]; idPrefix: string }) {
  return (
    <ul className="flex flex-col gap-5" data-usage-meters>
      {meters.map((meter) => {
        const labelId = `${idPrefix}-${meter.dimension}`;
        const value = copy.value.replace("{used}", meter.usedText).replace("{limit}", meter.limitText);
        return (
          <li key={meter.dimension} className="flex flex-col gap-2" data-usage-dimension={meter.dimension} data-usage-over={meter.over ? "true" : "false"}>
            <div className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
              <span id={labelId} className="type-label">{copy.dimensions[meter.dimension]}</span>
              <span className="text-dr-text [overflow-wrap:anywhere]" data-usage-value>{value}</span>
            </div>
            <div
              role="meter"
              aria-labelledby={labelId}
              aria-valuemin={0}
              aria-valuemax={meter.limit}
              aria-valuenow={Math.min(meter.used, meter.limit)}
              aria-valuetext={meter.over ? `${value}, ${copy.overLimit}` : value}
            >
              <svg aria-hidden="true" focusable="false" viewBox="0 0 100 8" preserveAspectRatio="none" className="block h-2 w-full overflow-hidden rounded-dr-full">
                <rect width="100" height="8" className="fill-dr-neutral-bg" />
                <rect width={fillPercent(meter)} height="8" className={cn(meter.over ? "fill-dr-error" : "fill-dr-primary")} />
              </svg>
            </div>
            {meter.over && <p className="type-caption font-medium text-dr-error" data-usage-over-label>{copy.overLimit}</p>}
            {meter.reserved > 0 && (
              <p className="type-caption text-dr-muted" data-usage-reserved>{copy.reserved.replace("{reserved}", meter.reservedText)}</p>
            )}
          </li>
        );
      })}
    </ul>
  );
}
