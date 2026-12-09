import { forwardIdentityRequest } from "../../../../../lib/api/identityGateway.ts";

/*
 * Same-origin route for the Identity API's operations: pre-authentication, sign-in, sign-out and the session state
 * (see lib/api/identityGateway.ts
 * for what is forwarded and why). The API origin is server configuration (DOCRELAY_API_ORIGIN) and is
 * read per request, so one build runs in every environment. Never cached.
 */
export const dynamic = "force-dynamic";

type RouteContext = { params: Promise<{ operation: string[] }> };

async function forward(request: Request, { params }: RouteContext): Promise<Response> {
  return forwardIdentityRequest(request, (await params).operation, { apiOrigin: process.env.DOCRELAY_API_ORIGIN });
}

export { forward as GET, forward as POST, forward as DELETE };
