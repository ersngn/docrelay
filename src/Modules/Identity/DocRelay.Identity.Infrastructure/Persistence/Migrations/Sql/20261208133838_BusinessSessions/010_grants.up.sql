-- I02 business sessions (ADR-015 Amendment A8.1/A8.2; owner decisions Q2, Q3).
-- identity.sessions: docrelay_control reads every column (the lookup by handle hash and the validity predicates), inserts
-- the new row without created_at and revoked_at (database default and NULL), and updates only last_seen_at and
-- revoked_at. No DELETE, TRUNCATE, REFERENCES or TRIGGER; no other application role gets anything. No row-level
-- security: a global Identity table like identity.users; its boundary is this grant.
GRANT SELECT ("id", "user_id", "audience", "secret_hash", "security_stamp_hash", "persistent", "created_at", "last_seen_at", "expires_at", "revoked_at"), INSERT ("id", "user_id", "audience", "secret_hash", "security_stamp_hash", "persistent", "last_seen_at", "expires_at"), UPDATE ("last_seen_at", "revoked_at") ON TABLE "identity"."sessions" TO "docrelay_control";
-- identity.users: the reviewed credential read path (one pinned statement in the application). The column grant itself
-- allows any docrelay_control statement to read these columns; the single-statement rule is an application guardrail.
GRANT SELECT ("password_hash", "two_factor_enabled") ON TABLE "identity"."users" TO "docrelay_control";
