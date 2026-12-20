import { forwardMeRequest } from "../../../../../lib/api/meGateway.ts";

/*
 * Same-origin route for the caller's own account operations (I04: MFA status, enrolment and disable, step-up, the
 * session list and revocation; see lib/api/meGateway.ts for what is forwarded and why). The API origin is server
 * configuration (DOCRELAY_API_ORIGIN), read per request. Never cached.
 */
export const dynamic = "force-dynamic";

type RouteContext = { params: Promise<{ path: string[] }> };

async function forward(request: Request, { params }: RouteContext): Promise<Response> {
  return forwardMeRequest(request, (await params).path, { apiOrigin: process.env.DOCRELAY_API_ORIGIN });
}

// OPTIONS, PUT and PATCH are exported too, so the gateway answers them with the same 404 instead of Next.js defaults.
export { forward as GET, forward as POST, forward as DELETE, forward as PUT, forward as PATCH, forward as OPTIONS };
