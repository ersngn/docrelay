-- identity.consent_records (ADR-015 Amendment A5): append-only evidence of what was accepted at activation.
-- docrelay_control may insert the six columns below and nothing else: no SELECT, UPDATE, DELETE or TRUNCATE, and never
-- recorded_at, which is always the database clock. No other application role gets anything. The table has no
-- row-level security: it is a global Identity table like identity.users, and its boundary is this grant.
GRANT INSERT ("id", "user_id", "document", "version", "decision", "locale") ON TABLE "identity"."consent_records" TO "docrelay_control";
