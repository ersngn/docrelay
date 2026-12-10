ALTER TABLE "contacts"."contacts" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "contacts"."contacts" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "contacts"."contacts" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
