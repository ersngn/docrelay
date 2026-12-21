/*
 * The portal's copy of the U01 audit allow-list (U01 design §5.2, §5.7): every recordable action code with its resource type,
 * the outcomes and the actor types of the contract's `AuditView`. It exists only to label rows and to offer the action filter;
 * the API decides what is recorded and returned. Two tests keep it equal to `AuditCatalog.Default` in both directions
 * (test/activity.test.ts reads the server catalog; the backend unit test reads this file), so a code added on either side
 * without a label fails whichever suite runs.
 */
export const AUDIT_ACTIONS = {
  "workspace.created": "workspace",
  "workspace.updated": "workspace",
  "workspace.settings_updated": "workspace_settings",
  "contact.created": "contact",
  "contact.updated": "contact",
  "contact.archived": "contact",
  "contact.restored": "contact",
  "template.created": "template",
  "template.metadata_updated": "template",
  "template.draft_created": "template-version",
  "template.fields_replaced": "template-version",
  "template.published": "template-version",
  "template.archived": "template",
  "template.duplicated": "template",
} as const;

export type AuditActionCode = keyof typeof AUDIT_ACTIONS;
export type AuditResourceType = (typeof AUDIT_ACTIONS)[AuditActionCode];

export const AUDIT_RESOURCE_TYPES = ["workspace", "workspace_settings", "contact", "template", "template-version"] as const satisfies readonly AuditResourceType[];
export const AUDIT_OUTCOMES = ["success", "denied", "failure"] as const;
export const AUDIT_ACTOR_TYPES = ["user", "recipient", "system", "platform_admin"] as const;

export type AuditOutcome = (typeof AUDIT_OUTCOMES)[number];
export type AuditActorType = (typeof AUDIT_ACTOR_TYPES)[number];

/** The filterable codes in a stable order (the catalog's order). */
export const AUDIT_ACTION_CODES = Object.keys(AUDIT_ACTIONS) as AuditActionCode[];

export function isAuditActionCode(value: string): value is AuditActionCode {
  return Object.hasOwn(AUDIT_ACTIONS, value);
}

export function isAuditResourceType(value: string): value is AuditResourceType {
  return (AUDIT_RESOURCE_TYPES as readonly string[]).includes(value);
}
