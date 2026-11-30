import type { ReactNode } from "react";

import { cn } from "../../lib/cn";
import { SkipLink } from "../navigation/SkipLink";

/*
 * RecipientShell — the mobile-first recipient frame (UI_Design_System.md §07 Recipient shell, UX §08):
 * content max 640 px, no business or ops navigation, an optional sticky action with safe-area padding
 * that never hides focused content (descendants keep a scroll margin above it). The organisation name
 * is shown only when the app passes it, which it must do only after the recipient grant is verified;
 * before that only the neutral product label appears. Server-renderable.
 */
export interface RecipientShellProps {
  skipLinkLabel: string;
  /** Neutral label shown before authorization (and as a subtitle after it). */
  productLabel: string;
  /** Only after the scoped recipient grant is verified. */
  organizationName?: string;
  /** End of the banner, e.g. the language slot. */
  headerContent?: ReactNode;
  footer?: ReactNode;
  stickyAction?: ReactNode;
  children: ReactNode;
}

export function RecipientShell({ skipLinkLabel, productLabel, organizationName, headerContent, footer, stickyAction, children }: RecipientShellProps) {
  return (
    <div className="flex min-h-dvh flex-col bg-dr-canvas text-dr-text">
      <SkipLink href="#main-content">{skipLinkLabel}</SkipLink>
      <header className="border-b border-dr-border bg-dr-surface">
        <div className="mx-auto flex min-h-16 w-full max-w-[40rem] items-center gap-3 px-4 py-2">
          <div className="min-w-0 flex-1">
            <p className="type-label [overflow-wrap:anywhere]">{organizationName ?? productLabel}</p>
            {organizationName && <p className="type-caption text-dr-muted [overflow-wrap:anywhere]">{productLabel}</p>}
          </div>
          {headerContent && <div className="flex shrink-0 items-center gap-2">{headerContent}</div>}
        </div>
      </header>
      <main id="main-content" tabIndex={-1} className="flex-1 focus:outline-none">
        <div data-recipient-content="" className={cn("mx-auto w-full max-w-[40rem] px-4 py-6", stickyAction && "[&_*]:scroll-mb-28")}>
          {children}
        </div>
      </main>
      {stickyAction && (
        <div data-sticky-action="" className="sticky bottom-0 z-20 border-t border-dr-border bg-dr-surface">
          <div className="mx-auto w-full max-w-[40rem] px-4 pt-3 pb-[max(0.75rem,env(safe-area-inset-bottom))]">{stickyAction}</div>
        </div>
      )}
      {footer && (
        <footer className="border-t border-dr-border">
          <p className="mx-auto w-full max-w-[40rem] px-4 py-4 type-caption text-dr-muted [overflow-wrap:anywhere]">{footer}</p>
        </footer>
      )}
    </div>
  );
}
