"use client";

import type { ReactNode } from "react";

import { useFocusOnMount } from "./useFocusOnMount.ts";

/* The heading of a state that replaces the form (acknowledgement, a rejected link, activation); it receives focus. */
export function StateHeading({ children }: { children: ReactNode }) {
  const heading = useFocusOnMount<HTMLHeadingElement>();
  return (
    <h1 ref={heading} tabIndex={-1} className="type-page [overflow-wrap:anywhere] focus:outline-none">
      {children}
    </h1>
  );
}
