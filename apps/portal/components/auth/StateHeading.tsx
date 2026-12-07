"use client";

import { useEffect, useRef, type ReactNode } from "react";

/*
 * The heading of a state that replaces the form (acknowledgement, a rejected link, activation). Focus moves
 * to it once, when it appears, so keyboard and screen-reader users start reading the new state from its top.
 */
export function StateHeading({ children }: { children: ReactNode }) {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => heading.current?.focus(), []);
  return (
    <h1 ref={heading} tabIndex={-1} className="type-page [overflow-wrap:anywhere] focus:outline-none">
      {children}
    </h1>
  );
}
