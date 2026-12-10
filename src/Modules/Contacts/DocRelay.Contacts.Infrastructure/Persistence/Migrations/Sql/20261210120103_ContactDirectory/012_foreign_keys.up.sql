ALTER TABLE "contacts"."contacts" ADD CONSTRAINT "fk_contacts_contacts_workspace" FOREIGN KEY ("workspace_id") REFERENCES "workspace"."workspaces" ("id") ON DELETE RESTRICT;
