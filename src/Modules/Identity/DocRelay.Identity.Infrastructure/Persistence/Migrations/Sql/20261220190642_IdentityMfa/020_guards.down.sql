-- Reverses 020_guards.up.sql (the triggers go with their tables; the functions are dropped here).
DROP TRIGGER IF EXISTS "mfa_failure_budgets_guard" ON "identity"."mfa_failure_budgets";
DROP TRIGGER IF EXISTS "step_up_grants_guard" ON "identity"."step_up_grants";
DROP TRIGGER IF EXISTS "mfa_challenges_guard" ON "identity"."mfa_challenges";
DROP TRIGGER IF EXISTS "mfa_recovery_codes_guard" ON "identity"."mfa_recovery_codes";
DROP TRIGGER IF EXISTS "mfa_setups_guard" ON "identity"."mfa_setups";
DROP TRIGGER IF EXISTS "mfa_authenticators_guard" ON "identity"."mfa_authenticators";
DROP FUNCTION "identity"."mfa_failure_budgets_guard"();
DROP FUNCTION "identity"."mfa_terminal_guard"();
DROP FUNCTION "identity"."mfa_authenticators_guard"();
