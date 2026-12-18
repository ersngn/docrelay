import type { TemplateFailure, TemplateView } from "./templateApi.ts";

/*
 * BUS-11 library state (T02-T02; as the C01 directory, lib/contacts/directory.ts). Pure functions:
 *  - every query (search term, archived view) has a generation; an answer for an older one is dropped;
 *  - a new query starts from the first page; "Load more" pages are merged by template id (keyset paging over
 *    `updated_at`: a template that moved between pages is shown once, with its latest copy). No total is shown;
 *  - the view is the API's `status` filter: omitted for the active view (draft and published), `archived` otherwise.
 */
export const LIBRARY_PAGE_SIZE = 24;

export interface LibraryQuery {
  search: string;
  archived: boolean;
}

export type LibraryStatus = "loading" | "ready" | "loadingMore" | "failed" | "failedMore";

export interface LibraryState {
  generation: number;
  query: LibraryQuery;
  items: TemplateView[];
  nextCursor: string | null;
  status: LibraryStatus;
  /** Why the last page failed (worded by the screen; Retry-After included). */
  failure?: TemplateFailure;
}

export function initialLibrary(query: LibraryQuery = { search: "", archived: false }): LibraryState {
  return { generation: 1, query, items: [], nextCursor: null, status: "loading" };
}

export function startQuery(state: LibraryState, query: LibraryQuery, generation: number = state.generation + 1): LibraryState {
  return { generation, query, items: [], nextCursor: null, status: "loading" };
}

export function startMore(state: LibraryState): LibraryState {
  return state.nextCursor === null || state.status === "loadingMore" ? state : { ...state, status: "loadingMore" };
}

export function mergeById(existing: readonly TemplateView[], incoming: readonly TemplateView[]): TemplateView[] {
  const order = new Map<string, TemplateView>();
  for (const item of existing) order.set(item.id, item);
  for (const item of incoming) order.set(item.id, item);
  return [...order.values()];
}

export function acceptPage(state: LibraryState, generation: number, page: { items: readonly TemplateView[]; nextCursor: string | null }, append: boolean): LibraryState {
  if (generation !== state.generation) return state;
  return { ...state, items: append ? mergeById(state.items, page.items) : mergeById([], page.items), nextCursor: page.nextCursor, status: "ready" };
}

export function acceptFailure(state: LibraryState, generation: number, append: boolean, failure?: TemplateFailure): LibraryState {
  if (generation !== state.generation) return state;
  return { ...state, status: append ? "failedMore" : "failed", failure };
}

export function statusFilter(query: LibraryQuery): "archived" | null {
  return query.archived ? "archived" : null;
}
