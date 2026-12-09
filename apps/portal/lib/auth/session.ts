import { cookies, headers } from "next/headers";
import { cache } from "react";

import { BUSINESS_COOKIE } from "../api/identityGateway.ts";
import { readBusinessSession, type BusinessSession } from "./sessionCheck.ts";

export type { BusinessSession } from "./sessionCheck.ts";

/** The current request's business session (server components and the guard port); see sessionCheck.ts. */
export const currentBusinessSession = cache(async (): Promise<BusinessSession> =>
  readBusinessSession((await cookies()).get(BUSINESS_COOKIE)?.value, await headers(), process.env.DOCRELAY_API_ORIGIN));
