"use client";

import { createContext, useContext } from "react";

/** Internal: lets SideNav adapt to the shell (tablet rail, close the mobile drawer on navigation). */
export interface ShellNavigationState {
  /** Tablet rail mode: labels become screen-reader-only between the tablet and desktop breakpoints. */
  collapsed: boolean;
  onNavigate?: () => void;
}

export const ShellNavigationContext = createContext<ShellNavigationState>({ collapsed: false });

export function useShellNavigation(): ShellNavigationState {
  return useContext(ShellNavigationContext);
}
