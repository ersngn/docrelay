"use client";

import { useEffect, useRef } from "react";

/**
 * A ref whose element receives focus once, when it appears: the start of a state that replaced the control the user
 * just used, so keyboard and screen-reader users continue from there instead of from the top of the page.
 */
export function useFocusOnMount<T extends HTMLElement>() {
  const element = useRef<T>(null);
  useEffect(() => element.current?.focus(), []);
  return element;
}
