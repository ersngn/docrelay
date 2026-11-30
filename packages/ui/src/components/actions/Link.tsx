import { Slot } from "radix-ui";
import { Children, cloneElement, forwardRef, type AnchorHTMLAttributes, type ReactElement } from "react";

import { cn } from "../../lib/cn";
import { focusRing, mobileHitArea } from "../../lib/styles";

/*
 * Link — navigational text link in the link token, always underlined (not colour alone).
 * `inline` sits inside running text (WCAG 2.5.8 inline exception, so no enlarged hit area);
 * `standalone` gets the ≥ 44 px mobile hit area. `asChild` styles a framework link (Next.js <Link>).
 */
type LinkBaseProps = AnchorHTMLAttributes<HTMLAnchorElement> & {
  variant?: "inline" | "standalone";
};

export type LinkProps = LinkBaseProps &
  (
    | { external?: false; newTabLabel?: undefined; asChild?: boolean }
    | {
        /** Opens in a new tab; rel always includes "noopener noreferrer". */
        external: true;
        /** Localized, screen-reader-only notice, e.g. "(opens in a new tab)". */
        newTabLabel: string;
        /** Not supported with `external` (the new-tab notice cannot be added to a slotted child). */
        asChild?: false;
      }
  );

/** Any new-tab link keeps noopener + noreferrer, whatever rel the caller adds. */
function safeRel(rel: string | undefined, newTab: boolean): string | undefined {
  if (!newTab) return rel;
  const tokens = new Set((rel ?? "").split(/\s+/).filter(Boolean));
  tokens.add("noopener");
  tokens.add("noreferrer");
  return [...tokens].join(" ");
}

export const Link = forwardRef<HTMLAnchorElement, LinkProps>(function Link(
  { variant = "inline", asChild = false, external, newTabLabel, className, children, target, rel, ...props },
  ref,
) {
  const classes = cn(
    "rounded-dr-sm text-dr-link underline decoration-1 underline-offset-2 hover:decoration-2 [overflow-wrap:anywhere]",
    focusRing,
    variant === "standalone" && cn("inline-flex items-center type-body font-medium", mobileHitArea),
    className,
  );
  const newTab = external || target === "_blank";
  const safety = { target: external ? "_blank" : target, rel: safeRel(rel, newTab) };
  if (asChild) {
    // The slotted child's own props win over the wrapper's, so its target/rel decide; a child that
    // opens a new tab still gets noopener + noreferrer merged into its rel.
    const child = Children.only(children) as ReactElement<AnchorHTMLAttributes<HTMLAnchorElement>>;
    const childTarget = child.props.target ?? safety.target;
    const childRel = safeRel(child.props.rel ?? rel, childTarget === "_blank");
    return (
      <Slot.Root ref={ref} className={classes} {...props} {...safety}>
        {cloneElement(child, { rel: childRel })}
      </Slot.Root>
    );
  }
  return (
    <a
      ref={ref}
      className={classes}
      data-link-variant={variant}
      {...props}
      {...safety}
    >
      {children}
      {external && <span className="sr-only"> {newTabLabel}</span>}
    </a>
  );
});
