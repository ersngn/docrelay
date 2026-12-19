-- W02 (design W02.md §5.1, ADR-023): column-level UPDATE for the runtime role. Registry: name, locale, time_zone, version,
-- updated_at only (OD-W02-7: billing country, currency and their verification stay with the billing flow; slug, status and
-- region are never updated here). Settings: the two defaults, version, updated_at (OD-W02-1: retention stays read-only;
-- OD-W02-3: settings.locale untouched). No DELETE. RLS tenant_scope (unchanged) confines every UPDATE and row lock to the
-- entered workspace.
GRANT UPDATE ("name", "locale", "time_zone", "version", "updated_at") ON TABLE "workspace"."workspaces" TO "docrelay_app";
GRANT UPDATE ("default_access_policy", "default_reminder_policy_id", "version", "updated_at") ON TABLE "workspace"."settings" TO "docrelay_app";
