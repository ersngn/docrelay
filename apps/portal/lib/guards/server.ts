import { cache } from "react";

import { decideOpsAccess, decideRecipientAccess, decideWorkspaceAccess } from "./decisions.ts";
import { currentBusinessSession } from "../auth/session.ts";
import { currentWorkspace } from "../workspaces/server.ts";
import { productionPorts } from "./ports.ts";

/*
 * Request-scoped guard entry points for layouts AND pages. App Router renders a layout and its page in
 * parallel, so a layout check alone does not stop a page from loading data: every guarded page must
 * call the same function (React `cache` makes it one decision per request) and render its own denial.
 * Known limit: on client-side navigation Next may keep a persistent layout's earlier render, so after
 * a mid-session revocation the old shell chrome can remain around the page's denial until a full load;
 * no new data is served. The Identity integration should force a full reload on 401/403 from the BFF.
 * Server-only (a `server-only` import marker is proposed; it needs dependency approval).
 */
export const requireWorkspaceAccess = cache((workspaceId: string) =>
  decideWorkspaceAccess(productionPorts(currentBusinessSession, currentWorkspace).business, workspaceId));
export const requireRecipientAccess = cache(() => decideRecipientAccess(productionPorts(currentBusinessSession).recipient));
export const requireOpsAccess = cache((permission?: string) => decideOpsAccess(productionPorts(currentBusinessSession).ops, permission));
