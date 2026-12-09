ALTER TABLE "workspace"."memberships" ADD CONSTRAINT "fk_memberships_workspace" FOREIGN KEY ("workspace_id") REFERENCES "workspace"."workspaces" ("id") ON DELETE RESTRICT;
ALTER TABLE "workspace"."memberships" ADD CONSTRAINT "fk_memberships_users" FOREIGN KEY ("user_id") REFERENCES "identity"."users" ("id") ON DELETE RESTRICT;
ALTER TABLE "workspace"."settings" ADD CONSTRAINT "fk_settings_workspace" FOREIGN KEY ("workspace_id") REFERENCES "workspace"."workspaces" ("id") ON DELETE RESTRICT;
ALTER TABLE "workspace"."creation_requests" ADD CONSTRAINT "fk_creation_requests_users" FOREIGN KEY ("user_id") REFERENCES "identity"."users" ("id") ON DELETE RESTRICT;
