import { cache } from "react";

import { decideOpsAccess, decideRecipientAccess, decideWorkspaceAccess } from "./decisions.ts";
import { productionPorts } from "./ports.ts";

/*
 * Request-scoped guard entry points for layouts AND pages. App Router renders a layout and its page in
 * parallel, so a layout check alone does not stop a page from loading data: every guarded page must
 * call the same function (React `cache` makes it one decision per request). Server-only.
 */
export const requireWorkspaceAccess = cache((workspaceId: string) => decideWorkspaceAccess(productionPorts().business, workspaceId));
export const requireRecipientAccess = cache(() => decideRecipientAccess(productionPorts().recipient));
export const requireOpsAccess = cache((permission?: string) => decideOpsAccess(productionPorts().ops, permission));
