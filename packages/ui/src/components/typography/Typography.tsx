import type { ElementType, HTMLAttributes, ReactNode } from "react";

import { cn } from "../../lib/cn";

/*
 * Typography — the approved scale (UI_Design_System.md §03) as `type-*` utilities (styles.css) and two
 * thin components. Visual style and heading level are independent, so the document outline stays
 * correct. Server-renderable (no client state).
 */
export type HeadingVariant = "display" | "page" | "section";
export type TextVariant = "body-lg" | "body" | "caption" | "label";
export type TextTone = "default" | "muted";

const HEADING: Record<HeadingVariant, string> = { display: "type-display", page: "type-page", section: "type-section" };
const TEXT: Record<TextVariant, string> = { "body-lg": "type-body-lg", body: "type-body", caption: "type-caption", label: "type-label" };
const TONE: Record<TextTone, string> = { default: "text-dr-text", muted: "text-dr-muted" };

export interface HeadingProps extends HTMLAttributes<HTMLHeadingElement> {
  level: 1 | 2 | 3 | 4 | 5 | 6;
  variant: HeadingVariant;
  children: ReactNode;
}

export function Heading({ level, variant, className, ...props }: HeadingProps) {
  const Tag = `h${level}` as const;
  return <Tag className={cn(HEADING[variant], "text-dr-text [overflow-wrap:anywhere]", className)} {...props} />;
}

export interface TextProps extends HTMLAttributes<HTMLElement> {
  variant?: TextVariant;
  tone?: TextTone;
  as?: ElementType;
  children: ReactNode;
}

export function Text({ variant = "body", tone = "default", as: Tag = "p", className, ...props }: TextProps) {
  return <Tag className={cn(TEXT[variant], TONE[tone], "[overflow-wrap:anywhere]", className)} {...props} />;
}
