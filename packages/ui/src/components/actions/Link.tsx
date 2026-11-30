import { Slot } from "radix-ui";
import { forwardRef, type AnchorHTMLAttributes } from "react";

import { cn } from "../../lib/cn";
import { focusRing, mobileHitArea } from "../../lib/styles";

/*
 * Link — navigational text link in the link token, always underlined (not colour alone).
 * `inline` sits inside running text (WCAG 2.5.8 inline exception, so no enlarged hit area);
 * `standalone` gets the ≥ 44 px mobile hit area. `asChild` styles a framework link (Next.js <Link>).
 */
type LinkBaseProps = AnchorHTMLAttributes<HTMLAnchorElement> & {
  variant?: "inline" | "standalone";
  asChild?: boolean;
};

export type LinkProps = LinkBaseProps &
  (
    | { external?: false; newTabLabel?: undefined }
    | {
        /** Opens in a new tab with rel="noopener noreferrer". */
        external: true;
        /** Localized, screen-reader-only notice, e.g. "(opens in a new tab)". */
        newTabLabel: string;
      }
  );

export const Link = forwardRef<HTMLAnchorElement, LinkProps>(function Link(
  { variant = "inline", asChild = false, external, newTabLabel, className, children, ...props },
  ref,
) {
  const classes = cn(
    "rounded-dr-sm text-dr-link underline decoration-1 underline-offset-2 hover:decoration-2 [overflow-wrap:anywhere]",
    focusRing,
    variant === "standalone" && cn("inline-flex items-center type-body font-medium", mobileHitArea),
    className,
  );
  if (asChild) {
    return (
      <Slot.Root ref={ref} className={classes} {...props}>
        {children}
      </Slot.Root>
    );
  }
  return (
    <a
      ref={ref}
      className={classes}
      data-link-variant={variant}
      {...(external ? { target: "_blank", rel: "noopener noreferrer" } : {})}
      {...props}
    >
      {children}
      {external && <span className="sr-only"> {newTabLabel}</span>}
    </a>
  );
});
