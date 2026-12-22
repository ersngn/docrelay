import type { MembershipRole } from "./types.ts";

/*
 * Business navigation model (Figma BUS-01 sidebar; roles from UX_Screen_Spec.md route headers).
 * Hiding an item is PRESENTATION ONLY: every page still authorizes on the server, and the API stays
 * authoritative for each resource. Paths are relative to /{locale}/w/{workspaceId}.
 */
export type BusinessNavKey =
  | "home"
  | "dashboard"
  | "collections"
  | "reviews"
  | "contacts"
  | "templates"
  | "automation"
  | "activity"
  | "exports"
  | "team"
  | "billing"
  | "settings"
  | "data"
  | "help";

export interface BusinessNavItem {
  key: BusinessNavKey;
  path: string;
  /** Roles that see the item (UX spec "Rol"); omitted = every member. */
  roles?: readonly MembershipRole[];
}

const ITEMS: readonly BusinessNavItem[] = [
  { key: "home", path: "" },
  { key: "dashboard", path: "/dashboard" },
  { key: "collections", path: "/collections" },
  { key: "reviews", path: "/reviews" },
  { key: "contacts", path: "/contacts" },
  { key: "templates", path: "/templates" },
  { key: "automation", path: "/automation" },
  // BUS-14 (U01-T02, OD-U01-2): Owner and Admin until K01 defines the scoped read for Member and Viewer.
  { key: "activity", path: "/activity", roles: ["owner", "admin"] },
  { key: "exports", path: "/exports" },
  { key: "team", path: "/team" },
  // BUS-18: Owner; Admin views usage.
  { key: "billing", path: "/billing", roles: ["owner", "admin"] },
  // BUS-17 workspace part (W02, OD-W02-4): "Rol: O/A".
  { key: "settings", path: "/settings", roles: ["owner", "admin"] },
  // BUS-19: Owner; Admin only with a special grant (not modelled yet, so hidden).
  { key: "data", path: "/settings/data", roles: ["owner"] },
  { key: "help", path: "/help" },
];

/**
 * Destinations that exist (owner decision D-13): only these are shown, so no item leads to a page that is not built yet.
 * A story that adds a route adds its key here. Role filtering still applies (presentation only).
 */
const IMPLEMENTED: ReadonlySet<BusinessNavKey> = new Set<BusinessNavKey>(["home", "contacts", "templates", "activity", "billing", "settings"]);

export function businessNavigation(role: MembershipRole): BusinessNavItem[] {
  return ITEMS.filter((item) => IMPLEMENTED.has(item.key) && (!item.roles || item.roles.includes(role)));
}
