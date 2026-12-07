ALTER TABLE "workspace"."workspaces" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "workspace"."workspaces" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "workspace"."workspaces" TO "docrelay_app" USING ("id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);