import { cookies, headers } from "next/headers";
import { cache } from "react";

import { BUSINESS_COOKIE } from "../api/identityGateway.ts";
import { readDirectory, readWorkspace } from "./workspaceReads.ts";

/*
 * The current request's W01 reads (server components, layouts and the guard port). React `cache` makes each one a single
 * call per request; nothing is shared across requests, users or workspaces.
 */
async function context() {
  return { cookieValue: (await cookies()).get(BUSINESS_COOKIE)?.value, incoming: await headers(), apiOrigin: process.env.DOCRELAY_API_ORIGIN };
}

/** The first directory page (the switcher and the selection page show at most this many before "load more"). */
export const currentDirectory = cache(async (limit: number = 25) => readDirectory(await context(), { limit }));

export const currentWorkspace = cache(async (workspaceId: string) => readWorkspace(await context(), workspaceId));
