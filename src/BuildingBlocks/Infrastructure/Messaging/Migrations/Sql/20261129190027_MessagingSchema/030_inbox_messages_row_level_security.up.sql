ALTER TABLE "messaging"."inbox_messages" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "messaging"."inbox_messages" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "messaging"."inbox_messages" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);