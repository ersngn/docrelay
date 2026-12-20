import { cookies, headers } from "next/headers";
import { cache } from "react";

import { BUSINESS_COOKIE } from "../api/identityGateway.ts";
import { readSubscription, readUsage } from "./billingReads.ts";

/*
 * The current request's billing reads (BUS-18 and the home usage card). React `cache` makes each one a single call per
 * request; nothing is shared across requests, users or workspaces.
 */
async function context() {
  return { cookieValue: (await cookies()).get(BUSINESS_COOKIE)?.value, incoming: await headers(), apiOrigin: process.env.DOCRELAY_API_ORIGIN };
}

export const currentSubscription = cache(async (workspaceId: string) => readSubscription(await context(), workspaceId));

export const currentUsage = cache(async (workspaceId: string) => readUsage(await context(), workspaceId));
