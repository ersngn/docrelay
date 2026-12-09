import { forwardWorkspacesRequest } from "../../../../../lib/api/workspacesGateway.ts";

/*
 * Same-origin route for the W01 Workspaces operations (see lib/api/workspacesGateway.ts for what is forwarded and why).
 * The API origin is server configuration (DOCRELAY_API_ORIGIN), read per request. Never cached.
 */
export const dynamic = "force-dynamic";

type RouteContext = { params: Promise<{ path?: string[] }> };

async function forward(request: Request, { params }: RouteContext): Promise<Response> {
  return forwardWorkspacesRequest(request, (await params).path ?? [], { apiOrigin: process.env.DOCRELAY_API_ORIGIN });
}

export { forward as GET, forward as POST, forward as DELETE, forward as PUT, forward as PATCH };
