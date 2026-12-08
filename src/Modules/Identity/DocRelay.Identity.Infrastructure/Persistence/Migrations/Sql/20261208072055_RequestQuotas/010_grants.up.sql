-- identity.request_quotas (ADR-015 Amendment A6): shared per-client quota windows of the anonymous Identity operations.
-- docrelay_control reads and writes the four columns (the atomic upsert needs SELECT, INSERT and UPDATE; RETURNING needs
-- SELECT) and deletes expired rows (the bounded purge; DELETE has no column form). No TRUNCATE, REFERENCES or TRIGGER,
-- and no other application role gets anything. The table has no row-level security: it holds no tenant or account
-- data (keyed hashes of client partitions only), and its boundary is this grant.
GRANT SELECT ("operation", "partition_hash", "window_ends_at", "permits_used"), INSERT ("operation", "partition_hash", "window_ends_at", "permits_used"), UPDATE ("window_ends_at", "permits_used") ON TABLE "identity"."request_quotas" TO "docrelay_control";
GRANT DELETE ON TABLE "identity"."request_quotas" TO "docrelay_control";
