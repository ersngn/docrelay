ALTER TABLE "audit"."audit_events" ADD CONSTRAINT "fk_audit_audit_events_workspace" FOREIGN KEY ("workspace_id") REFERENCES "workspace"."workspaces" ("id") ON DELETE RESTRICT;
