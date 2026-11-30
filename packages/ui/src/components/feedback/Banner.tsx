import { CircleAlert, CircleCheck, Info, TriangleAlert, X } from "lucide-react";
import type { ReactNode } from "react";

import { cn } from "../../lib/cn";
import { focusRing } from "../../lib/styles";
import type { StatusTone } from "../../status/statuses";

/*
 * Banner — persistent page-level message (UI_Design_System.md §04): permanent errors stay on screen.
 * Tone = icon + title + text, not colour alone. Errors are announced as alerts, other tones politely
 * (override with `live`). Dismissal is optional and needs a localized label.
 */
export type BannerTone = Exclude<StatusTone, "neutral">;

const TONES: Record<BannerTone, { box: string; icon: string; Icon: typeof Info }> = {
  info: { box: "border-dr-info bg-dr-info-bg", icon: "text-dr-info", Icon: Info },
  success: { box: "border-dr-success bg-dr-success-bg", icon: "text-dr-success", Icon: CircleCheck },
  warning: { box: "border-dr-warning bg-dr-warning-bg", icon: "text-dr-warning", Icon: TriangleAlert },
  error: { box: "border-dr-error bg-dr-error-bg", icon: "text-dr-error", Icon: CircleAlert },
};

type Dismiss = { onDismiss: () => void; dismissLabel: string } | { onDismiss?: undefined; dismissLabel?: undefined };

export type BannerProps = {
  tone: BannerTone;
  title: ReactNode;
  children?: ReactNode;
  action?: ReactNode;
  /** Defaults: error → "assertive" (role=alert), others → "polite" (role=status). */
  live?: "assertive" | "polite" | "off";
  className?: string;
} & Dismiss;

export function Banner({ tone, title, children, action, live, onDismiss, dismissLabel, className }: BannerProps) {
  const { box, icon, Icon } = TONES[tone];
  const politeness = live ?? (tone === "error" ? "assertive" : "polite");
  const role = politeness === "assertive" ? "alert" : politeness === "polite" ? "status" : undefined;
  return (
    <div role={role} data-tone={tone} className={cn("flex items-start gap-3 rounded-dr-lg border border-s-4 p-4 text-dr-text", box, className)}>
      <Icon aria-hidden="true" className={cn("mt-0.5 size-5 shrink-0", icon)} />
      <div className="min-w-0 flex-1">
        <p className="type-label [overflow-wrap:anywhere]">{title}</p>
        {children && <div className="mt-0.5 type-body [overflow-wrap:anywhere]">{children}</div>}
        {action && <div className="mt-3 flex flex-wrap gap-2">{action}</div>}
      </div>
      {onDismiss && (
        <button
          type="button"
          aria-label={dismissLabel}
          onClick={onDismiss}
          className={cn("-m-1 inline-flex size-8 shrink-0 items-center justify-center rounded-dr-md text-dr-text hover:bg-dr-surface max-tablet:size-11", focusRing)}
        >
          <X aria-hidden="true" className="size-4" />
        </button>
      )}
    </div>
  );
}
