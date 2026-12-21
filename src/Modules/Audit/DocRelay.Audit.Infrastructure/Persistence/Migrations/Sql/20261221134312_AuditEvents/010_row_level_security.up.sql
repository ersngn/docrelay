ALTER TABLE "audit"."audit_events" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "audit"."audit_events" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "audit"."audit_events" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
