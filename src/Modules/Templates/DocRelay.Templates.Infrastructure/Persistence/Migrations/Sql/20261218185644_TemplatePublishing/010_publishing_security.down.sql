-- Development only: restores the T02 policy and grants and drops the T03 backstops (design T03 §9).
DROP TRIGGER "guard_field_write" ON "templates"."template_fields";
DROP FUNCTION "templates"."guard_field_write"();
DROP TRIGGER "guard_template_transition" ON "templates"."templates";
DROP FUNCTION "templates"."guard_template_transition"();
REVOKE UPDATE ("status", "published_at", "name") ON TABLE "templates"."template_versions" FROM "docrelay_app";
REVOKE UPDATE ("status", "current_published_version_id") ON TABLE "templates"."templates" FROM "docrelay_app";
DROP POLICY "template_pointer_published" ON "templates"."templates";
DROP POLICY "version_update_from_draft" ON "templates"."template_versions";
CREATE POLICY "version_update_draft_only" ON "templates"."template_versions" AS RESTRICTIVE FOR UPDATE USING ("status" = 'draft') WITH CHECK ("status" = 'draft');
