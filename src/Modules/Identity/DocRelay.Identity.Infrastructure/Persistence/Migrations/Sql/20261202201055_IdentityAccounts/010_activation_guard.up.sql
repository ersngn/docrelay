-- ADR-015 Amendment A2: the single allowed transition of confirmation, password and display name (pending -> confirmed
-- with a password, a display name and fresh stamps). Plain trigger function, not SECURITY DEFINER, no application role
-- may execute it, ENABLE ALWAYS so replica mode cannot skip it. The CHECK and the default are in the EF model.
CREATE FUNCTION "identity"."users_activation_guard"() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
BEGIN
  IF OLD.email_confirmed THEN
    RAISE EXCEPTION 'identity.users: a confirmed account cannot change its confirmation, password or display name'
      USING ERRCODE = 'check_violation';
  ELSIF NEW.email_confirmed THEN
    IF NEW.password_hash IS NULL OR NEW.display_name IS NULL
       OR NEW.security_stamp IS NOT DISTINCT FROM OLD.security_stamp
       OR NEW.concurrency_stamp IS NOT DISTINCT FROM OLD.concurrency_stamp THEN
      RAISE EXCEPTION 'identity.users: activation needs a password, a display name and new stamps'
        USING ERRCODE = 'check_violation';
    END IF;
  ELSIF NEW.password_hash IS NOT NULL OR NEW.display_name IS NOT NULL THEN
    RAISE EXCEPTION 'identity.users: a pending account receives a password or display name only by activation'
      USING ERRCODE = 'check_violation';
  END IF;
  RETURN NEW;
END
$guard$;
REVOKE ALL ON FUNCTION "identity"."users_activation_guard"() FROM PUBLIC;
CREATE TRIGGER "users_activation_guard" BEFORE UPDATE OF "email_confirmed", "password_hash", "display_name" ON "identity"."users"
  FOR EACH ROW EXECUTE FUNCTION "identity"."users_activation_guard"();
ALTER TABLE "identity"."users" ENABLE ALWAYS TRIGGER "users_activation_guard";
