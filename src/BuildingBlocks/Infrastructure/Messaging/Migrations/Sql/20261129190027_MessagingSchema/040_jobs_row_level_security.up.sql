ALTER TABLE "messaging"."jobs" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "messaging"."jobs" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "messaging"."jobs" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);