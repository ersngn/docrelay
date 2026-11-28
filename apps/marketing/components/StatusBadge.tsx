import { Icon, type IconName } from "./Icon";

export type PreviewStatus = "accepted" | "review" | "rejected" | "pending";

// UI_Design_System §06: badge = tone + icon + text; colour is never the only signal.
const TONES: Record<PreviewStatus, { icon: IconName; className: string }> = {
  accepted: { icon: "check", className: "bg-dr-success-bg text-dr-success" },
  review: { icon: "eye", className: "bg-dr-info-bg text-dr-info" },
  rejected: { icon: "alert", className: "bg-dr-error-bg text-dr-error" },
  pending: { icon: "clock", className: "bg-dr-neutral-bg text-dr-neutral" },
};

export function isPreviewStatus(value: string): value is PreviewStatus {
  return value in TONES;
}

export function StatusBadge({ status, label }: { status: PreviewStatus; label: string }) {
  const tone = TONES[status];
  return (
    <span className={`inline-flex shrink-0 items-center gap-1 rounded-dr-full px-2 py-0.5 text-xs leading-5 font-semibold ${tone.className}`}>
      <Icon name={tone.icon} size={14} />
      {label}
    </span>
  );
}
