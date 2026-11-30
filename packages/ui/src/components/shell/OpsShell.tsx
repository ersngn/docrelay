import { ShieldCheck } from "lucide-react";

import { Badge } from "../status/Badge";
import { AppShell, type AppShellProps } from "./AppShell";

/*
 * OpsShell — the platform-operations frame (UI_Design_System.md §07 Platform Admin: same tokens, a
 * clearly visible Ops marker). Separate from the business shell: no workspace switcher and only the
 * ops navigation the app passes; it never links to tenant documents or recipient data.
 */
export interface OpsShellProps extends Omit<AppShellProps, "variant" | "marker" | "navigationHeader"> {
  /** Localized marker text, e.g. "Platform operasyonları" / "Platform operations". */
  markerLabel: string;
}

export function OpsShell({ markerLabel, ...props }: OpsShellProps) {
  return <AppShell {...props} variant="ops" marker={<Badge tone="warning" icon={<ShieldCheck />}>{markerLabel}</Badge>} />;
}
