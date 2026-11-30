import { Archive, Check, CircleAlert, Clock, Eye, File, Link as LinkIcon, Lock, Minus, Play, Shield, ShieldAlert, X, type LucideIcon } from "lucide-react";

import { OVERDUE, statusDefinition, type StatusDefinition, type StatusIcon, type StatusRef } from "../../status/statuses";
import { Badge } from "./Badge";

/*
 * StatusBadge — tone + icon + label from the approved §06 dictionary (owner decision 2026-11-30).
 * Strongly typed: Collection, Requirement and Access statuses are separate kinds; Overdue is a
 * separate flag (OverdueBadge) shown next to the lifecycle status. `label` is the localized text
 * (approved TR labels: `statusDefinition(ref).approvedTrLabel`; EN comes from the F05-T03 catalog).
 */
const ICONS: Record<StatusIcon, LucideIcon> = {
  file: File,
  play: Play,
  check: Check,
  x: X,
  archive: Archive,
  clock: Clock,
  shield: Shield,
  eye: Eye,
  alert: CircleAlert,
  minus: Minus,
  "shield-alert": ShieldAlert,
  link: LinkIcon,
  lock: Lock,
};

function DictionaryBadge({ def, label, className }: { def: StatusDefinition; label: string; className?: string }) {
  const Icon = ICONS[def.icon];
  return (
    <Badge tone={def.tone} icon={<Icon data-icon={def.icon} />} data-status={def.key} className={className}>
      {label}
    </Badge>
  );
}

export type StatusBadgeProps = StatusRef & { label: string; className?: string };

export function StatusBadge({ label, className, ...ref }: StatusBadgeProps) {
  return <DictionaryBadge def={statusDefinition(ref as StatusRef)} label={label} className={className} />;
}

export function OverdueBadge({ label, className }: { label: string; className?: string }) {
  return <DictionaryBadge def={OVERDUE} label={label} className={className} />;
}
