ALTER TABLE "messaging"."outbox_messages" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "messaging"."outbox_messages" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "messaging"."outbox_messages" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);