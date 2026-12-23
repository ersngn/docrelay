ALTER TABLE "automation"."notifications" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "automation"."notifications" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "automation"."notifications" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE "automation"."delivery_attempts" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "automation"."delivery_attempts" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "automation"."delivery_attempts" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
