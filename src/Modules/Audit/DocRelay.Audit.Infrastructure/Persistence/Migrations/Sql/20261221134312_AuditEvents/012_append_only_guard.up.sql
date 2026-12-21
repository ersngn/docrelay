-- U01 design §5.1: defence in depth for the append-only audit rows. The runtime role has no UPDATE, DELETE or TRUNCATE
-- privilege (42501 before any trigger); these triggers additionally refuse owner DML. They do not make the table immutable:
-- the owner can disable or drop them, and a superuser bypasses them. Plain trigger function, not SECURITY DEFINER, no
-- application role may execute it, ENABLE ALWAYS so replica mode cannot skip it.
CREATE FUNCTION "audit"."audit_events_append_only"() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
BEGIN
  RAISE EXCEPTION 'audit.audit_events is append-only' USING ERRCODE = 'restrict_violation';
END
$guard$;
REVOKE ALL ON FUNCTION "audit"."audit_events_append_only"() FROM PUBLIC;
CREATE TRIGGER "audit_events_no_update_delete" BEFORE UPDATE OR DELETE ON "audit"."audit_events"
  FOR EACH ROW EXECUTE FUNCTION "audit"."audit_events_append_only"();
CREATE TRIGGER "audit_events_no_truncate" BEFORE TRUNCATE ON "audit"."audit_events"
  FOR EACH STATEMENT EXECUTE FUNCTION "audit"."audit_events_append_only"();
ALTER TABLE "audit"."audit_events" ENABLE ALWAYS TRIGGER "audit_events_no_update_delete";
ALTER TABLE "audit"."audit_events" ENABLE ALWAYS TRIGGER "audit_events_no_truncate";
