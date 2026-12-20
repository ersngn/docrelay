-- I04 monotonic guards (ADR-015 A11; design note I04 §5.2): application-independent checks that a compromised or buggy
-- control-plane statement cannot rewind replay, attempt or terminal state. Plain trigger functions, not SECURITY DEFINER,
-- no application role may execute them, ENABLE ALWAYS so replica mode cannot skip them.
-- Precondition: no account may claim MFA without an authenticator (none can exist before I04).
DO $precondition$
BEGIN
  IF EXISTS (SELECT 1 FROM "identity"."users" WHERE "two_factor_enabled") THEN
    RAISE EXCEPTION 'identity.users: an account has two_factor_enabled without an MFA authenticator' USING ERRCODE = 'check_violation';
  END IF;
END
$precondition$;

CREATE FUNCTION "identity"."mfa_authenticators_guard"() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
BEGIN
  -- The replay record only moves forward, except when a disabled authenticator is enabled again (re-enrolment).
  IF NEW.last_used_step < OLD.last_used_step AND NOT (OLD.disabled_at IS NOT NULL AND NEW.disabled_at IS NULL) THEN
    RAISE EXCEPTION 'identity.mfa_authenticators: last_used_step cannot decrease' USING ERRCODE = 'check_violation';
  END IF;
  RETURN NEW;
END
$guard$;
REVOKE ALL ON FUNCTION "identity"."mfa_authenticators_guard"() FROM PUBLIC;
CREATE TRIGGER "mfa_authenticators_guard" BEFORE UPDATE ON "identity"."mfa_authenticators"
  FOR EACH ROW EXECUTE FUNCTION "identity"."mfa_authenticators_guard"();
ALTER TABLE "identity"."mfa_authenticators" ENABLE ALWAYS TRIGGER "mfa_authenticators_guard";

CREATE FUNCTION "identity"."mfa_terminal_guard"() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
DECLARE
  old_row jsonb := to_jsonb(OLD);
  new_row jsonb := to_jsonb(NEW);
  column_name text;
BEGIN
  -- A terminal timestamp, once set, never changes again.
  FOREACH column_name IN ARRAY TG_ARGV LOOP
    IF old_row ->> column_name IS NOT NULL AND (new_row ->> column_name) IS DISTINCT FROM (old_row ->> column_name) THEN
      RAISE EXCEPTION 'identity.%: % is terminal', TG_TABLE_NAME, column_name USING ERRCODE = 'check_violation';
    END IF;
  END LOOP;
  -- Attempts and failures never decrease (a budget only within its window).
  IF TG_TABLE_NAME = 'mfa_challenges' THEN
    IF NEW.failed_attempts < OLD.failed_attempts THEN
      RAISE EXCEPTION 'identity.mfa_challenges: failed_attempts cannot decrease' USING ERRCODE = 'check_violation';
    END IF;
  END IF;
  RETURN NEW;
END
$guard$;
REVOKE ALL ON FUNCTION "identity"."mfa_terminal_guard"() FROM PUBLIC;
CREATE TRIGGER "mfa_setups_guard" BEFORE UPDATE ON "identity"."mfa_setups"
  FOR EACH ROW EXECUTE FUNCTION "identity"."mfa_terminal_guard"('consumed_at', 'superseded_at');
ALTER TABLE "identity"."mfa_setups" ENABLE ALWAYS TRIGGER "mfa_setups_guard";
CREATE TRIGGER "mfa_recovery_codes_guard" BEFORE UPDATE ON "identity"."mfa_recovery_codes"
  FOR EACH ROW EXECUTE FUNCTION "identity"."mfa_terminal_guard"('used_at', 'revoked_at');
ALTER TABLE "identity"."mfa_recovery_codes" ENABLE ALWAYS TRIGGER "mfa_recovery_codes_guard";
CREATE TRIGGER "mfa_challenges_guard" BEFORE UPDATE ON "identity"."mfa_challenges"
  FOR EACH ROW EXECUTE FUNCTION "identity"."mfa_terminal_guard"('consumed_at');
ALTER TABLE "identity"."mfa_challenges" ENABLE ALWAYS TRIGGER "mfa_challenges_guard";
CREATE TRIGGER "step_up_grants_guard" BEFORE UPDATE ON "identity"."step_up_grants"
  FOR EACH ROW EXECUTE FUNCTION "identity"."mfa_terminal_guard"('consumed_at', 'superseded_at');
ALTER TABLE "identity"."step_up_grants" ENABLE ALWAYS TRIGGER "step_up_grants_guard";

CREATE FUNCTION "identity"."mfa_failure_budgets_guard"() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
BEGIN
  -- Only the window's end resets a budget: a new window starts at least 24 hours after the old one, with one failure.
  -- Within a window the failures never decrease, and the cooldown changes only together with a new failure.
  IF NEW.window_started_at IS DISTINCT FROM OLD.window_started_at THEN
    IF NEW.window_started_at < OLD.window_started_at + interval '24 hours' OR NEW.failures <> 1 THEN
      RAISE EXCEPTION 'identity.mfa_failure_budgets: a budget cannot be reset within its window' USING ERRCODE = 'check_violation';
    END IF;
  ELSIF NEW.failures < OLD.failures
     OR (NEW.failures = OLD.failures AND NEW.cooldown_until IS DISTINCT FROM OLD.cooldown_until) THEN
    RAISE EXCEPTION 'identity.mfa_failure_budgets: a budget cannot be reset within its window' USING ERRCODE = 'check_violation';
  END IF;
  RETURN NEW;
END
$guard$;
REVOKE ALL ON FUNCTION "identity"."mfa_failure_budgets_guard"() FROM PUBLIC;
CREATE TRIGGER "mfa_failure_budgets_guard" BEFORE UPDATE ON "identity"."mfa_failure_budgets"
  FOR EACH ROW EXECUTE FUNCTION "identity"."mfa_failure_budgets_guard"();
ALTER TABLE "identity"."mfa_failure_budgets" ENABLE ALWAYS TRIGGER "mfa_failure_budgets_guard";
