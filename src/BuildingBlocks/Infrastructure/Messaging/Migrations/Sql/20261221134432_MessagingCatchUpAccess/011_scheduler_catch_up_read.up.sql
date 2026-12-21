-- U01 design §5.4 step 3 (ADR-016 Amendment A1): the scheduler reads the metadata of the subscribed catch-up pair only
-- (audit.audit_requested -> audit.recorder): identifiers, workspace ids, types, statuses and delivery keys. No payload,
-- aggregate, correlation, error or attempt column; no write; one narrowed FOR SELECT policy per table naming only it.
GRANT SELECT ("id", "workspace_id", "event_type", "status") ON TABLE "messaging"."outbox_messages" TO "docrelay_scheduler";
GRANT SELECT ("workspace_id", "consumer", "message_id") ON TABLE "messaging"."inbox_messages" TO "docrelay_scheduler";
GRANT SELECT ("id", "workspace_id", "job_type", "idempotency_key", "status") ON TABLE "messaging"."jobs" TO "docrelay_scheduler";
CREATE POLICY "catch_up_scheduler_select" ON "messaging"."outbox_messages" AS PERMISSIVE FOR SELECT TO "docrelay_scheduler"
  USING ("event_type" = 'audit.audit_requested');
CREATE POLICY "catch_up_scheduler_select" ON "messaging"."inbox_messages" AS PERMISSIVE FOR SELECT TO "docrelay_scheduler"
  USING ("consumer" = 'audit.recorder');
CREATE POLICY "catch_up_scheduler_select" ON "messaging"."jobs" AS PERMISSIVE FOR SELECT TO "docrelay_scheduler"
  USING ("job_type" = 'event.deliver' AND "idempotency_key" LIKE 'deliver:%:audit.recorder');
