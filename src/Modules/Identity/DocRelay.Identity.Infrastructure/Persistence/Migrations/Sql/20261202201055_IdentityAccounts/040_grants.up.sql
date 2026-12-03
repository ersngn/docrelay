-- Exact column grants (owner decisions D1/D2, ADR-015 Amendment A2). Nothing at table level, no DELETE, never
-- password_hash SELECT. docrelay_control may not insert confirmation, password or display name (every new account is
-- pending); its UPDATE of them is limited by users_activation_guard.
GRANT SELECT ("id", "user_name", "normalized_user_name", "email", "normalized_email", "email_confirmed", "security_stamp", "concurrency_stamp", "locale") ON TABLE "identity"."users" TO "docrelay_control";
GRANT INSERT ("id", "user_name", "normalized_user_name", "email", "normalized_email", "security_stamp", "concurrency_stamp", "phone_number_confirmed", "two_factor_enabled", "lockout_enabled", "access_failed_count", "locale", "time_zone") ON TABLE "identity"."users" TO "docrelay_control";
GRANT UPDATE ("email_confirmed", "password_hash", "display_name", "security_stamp", "concurrency_stamp") ON TABLE "identity"."users" TO "docrelay_control";
GRANT SELECT ("user_id", "login_provider", "name", "value") ON TABLE "identity"."user_tokens" TO "docrelay_control";
GRANT INSERT ("user_id", "login_provider", "name", "value") ON TABLE "identity"."user_tokens" TO "docrelay_control";
GRANT UPDATE ("value") ON TABLE "identity"."user_tokens" TO "docrelay_control";
GRANT INSERT ("id", "user_id", "kind", "recipient_email", "locale", "payload", "key_version", "status", "attempt_count", "max_attempts", "available_at", "expires_at") ON TABLE "identity"."outbound_messages" TO "docrelay_control";
GRANT SELECT ("id", "user_id", "kind", "status", "created_at") ON TABLE "identity"."outbound_messages" TO "docrelay_control";
GRANT SELECT ("id", "kind", "recipient_email", "locale", "payload", "key_version", "status", "attempt_count", "max_attempts", "available_at", "lease_until", "lease_token", "expires_at") ON TABLE "identity"."outbound_messages" TO "docrelay_mailer";
GRANT UPDATE ("status", "attempt_count", "available_at", "lease_until", "lease_token", "last_error_code", "sent_at") ON TABLE "identity"."outbound_messages" TO "docrelay_mailer";
