import type { ContactView } from "./contactRules.ts";

/*
 * Directory state (C01-T02 D-4). Pure functions, so the rules are unit-tested:
 *  - every query (search term, archived view) gets a new generation; an answer for an older generation is dropped, so a
 *    slow earlier search can never overwrite a newer one;
 *  - a new query starts from the first page (the cursor belongs to the query that produced it);
 *  - pages are merged by contact id: a contact that moved between pages while the user paged (keyset paging over
 *    `updated_at`, C01 D10) is shown once, with its latest copy, at its first position. No snapshot consistency is claimed,
 *    and no total is shown (the API returns none);
 *  - the search term is trimmed only to decide whether there is a search; the API applies its own rules to it.
 */
export const PAGE_SIZE = 25;

export interface DirectoryQuery {
  search: string;
  archived: boolean;
}

export type DirectoryStatus = "loading" | "ready" | "loadingMore" | "failed" | "failedMore";

export interface DirectoryState {
  generation: number;
  query: DirectoryQuery;
  items: ContactView[];
  nextCursor: string | null;
  status: DirectoryStatus;
}

export function initialDirectory(query: DirectoryQuery = { search: "", archived: false }): DirectoryState {
  return { generation: 1, query, items: [], nextCursor: null, status: "loading" };
}

/** A new query (or a refresh of the same one): a newer generation, the first page, nothing shown from before. */
export function startQuery(state: DirectoryState, query: DirectoryQuery, generation: number = state.generation + 1): DirectoryState {
  return { generation, query, items: [], nextCursor: null, status: "loading" };
}

export function startMore(state: DirectoryState): DirectoryState {
  return state.nextCursor === null || state.status === "loadingMore" ? state : { ...state, status: "loadingMore" };
}

export function mergeById(existing: readonly ContactView[], incoming: readonly ContactView[]): ContactView[] {
  const order = new Map<string, ContactView>();
  for (const contact of existing) order.set(contact.id, contact);
  for (const contact of incoming) order.set(contact.id, contact);
  return [...order.values()];
}

/** Applies a page answered for `generation`; an answer for an older generation changes nothing. */
export function acceptPage(state: DirectoryState, generation: number, page: { items: readonly ContactView[]; nextCursor: string | null }, append: boolean): DirectoryState {
  if (generation !== state.generation) return state;
  const items = append ? mergeById(state.items, page.items) : mergeById([], page.items);
  return { ...state, items, nextCursor: page.nextCursor, status: "ready" };
}

export function acceptFailure(state: DirectoryState, generation: number, append: boolean): DirectoryState {
  if (generation !== state.generation) return state;
  return { ...state, status: append ? "failedMore" : "failed" };
}

/** Replaces one contact after a mutation; it leaves the list when it no longer belongs to the current view. */
export function reconcile(state: DirectoryState, contact: ContactView): DirectoryState {
  const belongs = contact.archived === state.query.archived;
  const has = state.items.some((item) => item.id === contact.id);
  if (!has) return state;
  return { ...state, items: belongs ? state.items.map((item) => (item.id === contact.id ? contact : item)) : state.items.filter((item) => item.id !== contact.id) };
}

/** The ListContacts query for a page. `groupId` is C02 and never sent. */
export function listQuery(query: DirectoryQuery, cursor: string | null): { limit: number; cursor?: string; search?: string; archived?: boolean } {
  const params: { limit: number; cursor?: string; search?: string; archived?: boolean } = { limit: PAGE_SIZE };
  if (cursor !== null) params.cursor = cursor;
  if (query.search.trim() !== "") params.search = query.search;
  if (query.archived) params.archived = true;
  return params;
}
