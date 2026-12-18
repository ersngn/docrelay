-- T03-T01 (design T03 §5.2-§5.4, ADR-022): publish-aware policies, the T03 runtime grants and two database backstops.
-- Published versions stay immutable for the runtime role (the restrictive UPDATE policy admits only draft rows and only
-- the complete draft -> published promotion); the template pointer may only reference a published version of the same
-- template; template state transitions and field writes are guarded by triggers (plain, not SECURITY DEFINER, no
-- application role may execute them, ENABLE ALWAYS so replica mode cannot skip them; failures raise check_violation).
DROP POLICY "version_update_draft_only" ON "templates"."template_versions";
CREATE POLICY "version_update_from_draft" ON "templates"."template_versions" AS RESTRICTIVE FOR UPDATE
  USING ("status" = 'draft')
  WITH CHECK (("status" = 'draft' AND "published_at" IS NULL AND "name" IS NULL)
           OR ("status" = 'published' AND "published_at" IS NOT NULL AND "name" IS NOT NULL));
-- USING (true): archived and published template rows stay visible to the RS-40 locking read (no RR-4 effect).
CREATE POLICY "template_pointer_published" ON "templates"."templates" AS RESTRICTIVE FOR UPDATE
  USING (true)
  WITH CHECK ("current_published_version_id" IS NULL OR EXISTS (
    SELECT 1 FROM "templates"."template_versions" v
    WHERE v."workspace_id" = "templates"."workspace_id" AND v."template_id" = "templates"."id"
      AND v."id" = "templates"."current_published_version_id" AND v."status" = 'published'));
GRANT UPDATE ("status", "current_published_version_id") ON TABLE "templates"."templates" TO "docrelay_app";
GRANT UPDATE ("status", "published_at", "name") ON TABLE "templates"."template_versions" TO "docrelay_app";

-- Template guard (I-3, I-4): archived is terminal; allowed transitions draft->published, draft->archived,
-- published->archived; the pointer is never cleared, changes only with a publish and only to a higher revision
-- (fail closed when a revision row is missing).
CREATE FUNCTION "templates"."guard_template_transition"() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
DECLARE
  old_revision integer;
  new_revision integer;
BEGIN
  IF OLD.status = 'archived' THEN
    RAISE EXCEPTION 'templates.templates: an archived template does not change' USING ERRCODE = 'check_violation';
  END IF;
  IF NEW.status <> OLD.status
     AND NOT ((OLD.status = 'draft' AND NEW.status IN ('published', 'archived')) OR (OLD.status = 'published' AND NEW.status = 'archived')) THEN
    RAISE EXCEPTION 'templates.templates: template status transition refused' USING ERRCODE = 'check_violation';
  END IF;
  IF NEW.current_published_version_id IS DISTINCT FROM OLD.current_published_version_id THEN
    IF NEW.current_published_version_id IS NULL OR NEW.status <> 'published' THEN
      RAISE EXCEPTION 'templates.templates: the published pointer changes only by a publish' USING ERRCODE = 'check_violation';
    END IF;
    IF OLD.current_published_version_id IS NOT NULL THEN
      SELECT v.revision INTO old_revision FROM "templates"."template_versions" v
        WHERE v.workspace_id = OLD.workspace_id AND v.id = OLD.current_published_version_id;
      SELECT v.revision INTO new_revision FROM "templates"."template_versions" v
        WHERE v.workspace_id = NEW.workspace_id AND v.id = NEW.current_published_version_id;
      IF NOT COALESCE(new_revision > old_revision, false) THEN
        RAISE EXCEPTION 'templates.templates: the published pointer only moves forward' USING ERRCODE = 'check_violation';
      END IF;
    END IF;
  END IF;
  RETURN NEW;
END
$guard$;
REVOKE ALL ON FUNCTION "templates"."guard_template_transition"() FROM PUBLIC;
CREATE TRIGGER "guard_template_transition" BEFORE UPDATE ON "templates"."templates"
  FOR EACH ROW EXECUTE FUNCTION "templates"."guard_template_transition"();
ALTER TABLE "templates"."templates" ENABLE ALWAYS TRIGGER "guard_template_transition";

-- Field-write guard (I-1 under concurrency): a field is inserted or deleted only while its version is a draft. The
-- locking read waits for a concurrent publish holding the draft row (RS-41) and then re-checks status = 'draft' on the
-- committed row; for the runtime role the restrictive UPDATE policy additionally hides published rows from locking reads.
CREATE FUNCTION "templates"."guard_field_write"() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
DECLARE
  target_workspace uuid;
  target_version uuid;
BEGIN
  IF TG_OP = 'DELETE' THEN
    target_workspace := OLD.workspace_id;
    target_version := OLD.template_version_id;
  ELSE
    target_workspace := NEW.workspace_id;
    target_version := NEW.template_version_id;
  END IF;
  PERFORM 1 FROM "templates"."template_versions" v
    WHERE v.workspace_id = target_workspace AND v.id = target_version AND v.status = 'draft'
    FOR SHARE;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'templates.template_fields: fields of a non-draft version do not change' USING ERRCODE = 'check_violation';
  END IF;
  IF TG_OP = 'DELETE' THEN
    RETURN OLD;
  END IF;
  RETURN NEW;
END
$guard$;
REVOKE ALL ON FUNCTION "templates"."guard_field_write"() FROM PUBLIC;
CREATE TRIGGER "guard_field_write" BEFORE INSERT OR DELETE ON "templates"."template_fields"
  FOR EACH ROW EXECUTE FUNCTION "templates"."guard_field_write"();
ALTER TABLE "templates"."template_fields" ENABLE ALWAYS TRIGGER "guard_field_write";
