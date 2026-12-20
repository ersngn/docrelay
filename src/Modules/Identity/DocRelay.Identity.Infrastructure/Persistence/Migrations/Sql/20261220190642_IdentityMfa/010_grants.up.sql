-- I04 MFA, second-factor budgets and step-up grants (ADR-015 Amendment A11; design note I04 revision 3.1 §5.2).
-- docrelay_control only: SELECT on every column; INSERT without the server time and the terminal timestamps; UPDATE only of
-- the state columns. No DELETE, TRUNCATE, REFERENCES or TRIGGER; no other application role gets anything. No row-level
-- security: global Identity tables like identity.sessions; their boundary is this grant and the monotonic guards (020).
GRANT SELECT ("user_id", "protected_secret", "last_used_step", "enabled_at", "disabled_at"), INSERT ("user_id", "protected_secret", "last_used_step", "enabled_at"), UPDATE ("protected_secret", "last_used_step", "enabled_at", "disabled_at") ON TABLE "identity"."mfa_authenticators" TO "docrelay_control";
GRANT SELECT ("id", "user_id", "session_id", "protected_secret", "created_at", "expires_at", "consumed_at", "superseded_at"), INSERT ("id", "user_id", "session_id", "protected_secret", "expires_at"), UPDATE ("consumed_at", "superseded_at") ON TABLE "identity"."mfa_setups" TO "docrelay_control";
GRANT SELECT ("id", "user_id", "code_hash", "created_at", "used_at", "revoked_at"), INSERT ("id", "user_id", "code_hash"), UPDATE ("used_at", "revoked_at") ON TABLE "identity"."mfa_recovery_codes" TO "docrelay_control";
GRANT SELECT ("id", "user_id", "binding_hash", "stamp_hash", "remember_me", "replaced_session_id", "created_at", "expires_at", "failed_attempts", "consumed_at"), INSERT ("id", "user_id", "binding_hash", "stamp_hash", "remember_me", "replaced_session_id", "expires_at", "failed_attempts"), UPDATE ("failed_attempts", "consumed_at") ON TABLE "identity"."mfa_challenges" TO "docrelay_control";
GRANT SELECT ("user_id", "factor", "window_started_at", "failures", "cooldown_until"), INSERT ("user_id", "factor", "window_started_at", "failures", "cooldown_until"), UPDATE ("window_started_at", "failures", "cooldown_until") ON TABLE "identity"."mfa_failure_budgets" TO "docrelay_control";
GRANT SELECT ("id", "session_id", "user_id", "action", "resource_id", "created_at", "expires_at", "consumed_at", "superseded_at"), INSERT ("id", "session_id", "user_id", "action", "resource_id", "expires_at"), UPDATE ("consumed_at", "superseded_at") ON TABLE "identity"."step_up_grants" TO "docrelay_control";
-- identity.users: the MFA flag joins the columns docrelay_control may update (with security_stamp and concurrency_stamp,
-- granted by I01); the activation guard does not watch these columns.
GRANT UPDATE ("two_factor_enabled") ON TABLE "identity"."users" TO "docrelay_control";
