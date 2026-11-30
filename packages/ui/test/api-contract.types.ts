/*
 * Type-level API contract (checked by `pnpm typecheck`; never executed). Each @ts-expect-error marks a
 * combination the public prop types must reject, so behaviour can never be silently dropped.
 */
import { createElement } from "react";

import type { ButtonProps } from "../src/components/actions/Button.tsx";
import type { LinkProps } from "../src/components/actions/Link.tsx";

const anchor = createElement("a", { href: "#collections" }, "Koleksiyonlar");

// Supported.
export const supported: (ButtonProps | LinkProps)[] = [
  { loading: true } satisfies ButtonProps,
  { disabled: true, onClick: () => {} } satisfies ButtonProps,
  { asChild: true, intent: "secondary", onClick: () => {}, children: anchor } satisfies ButtonProps,
  { href: "https://status.example.invalid", external: true, newTabLabel: "(yeni sekme)" } satisfies LinkProps,
  { asChild: true, children: anchor } satisfies LinkProps,
];

// A slotted link cannot be loading or disabled (no busy/disabled semantics exist for <a>).
// @ts-expect-error loading is not supported with asChild
export const slotLoading: ButtonProps = { asChild: true, loading: true, children: anchor };
// @ts-expect-error disabled is not supported with asChild
export const slotDisabled: ButtonProps = { asChild: true, disabled: true, children: anchor };
// @ts-expect-error icons are part of the child, not of a slotted Button
export const slotIcon: ButtonProps = { asChild: true, iconStart: anchor, children: anchor };

// The new-tab notice cannot be added to a slotted child.
// @ts-expect-error external is not supported with asChild
export const slotExternal: LinkProps = { asChild: true, external: true, newTabLabel: "(yeni sekme)", children: anchor };
