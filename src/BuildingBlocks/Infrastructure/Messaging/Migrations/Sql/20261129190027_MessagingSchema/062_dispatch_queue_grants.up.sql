GRANT USAGE ON SCHEMA "messaging" TO "docrelay_scheduler";
GRANT INSERT ("id", "workspace_hint_id", "job_id", "available_at", "max_attempts") ON TABLE "messaging"."dispatch_queue" TO "docrelay_app";
GRANT SELECT ("id", "workspace_hint_id", "job_id", "status", "available_at", "lease_until", "lease_token", "attempt_count", "max_attempts") ON TABLE "messaging"."dispatch_queue" TO "docrelay_scheduler";
GRANT UPDATE ("status", "available_at", "lease_until", "lease_token", "attempt_count") ON TABLE "messaging"."dispatch_queue" TO "docrelay_scheduler";