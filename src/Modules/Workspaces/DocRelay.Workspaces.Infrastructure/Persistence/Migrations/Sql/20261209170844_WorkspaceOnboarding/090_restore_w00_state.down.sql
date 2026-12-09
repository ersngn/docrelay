DROP POLICY IF EXISTS "workspace_member_directory" ON "workspace"."workspaces";
REVOKE INSERT ON TABLE "workspace"."workspaces" FROM "docrelay_app";
REVOKE SELECT ON TABLE "workspace"."workspaces" FROM "docrelay_control";
REVOKE USAGE ON SCHEMA "workspace" FROM "docrelay_control";
