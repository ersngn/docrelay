DROP POLICY "catch_up_scheduler_select" ON "messaging"."jobs";
DROP POLICY "catch_up_scheduler_select" ON "messaging"."inbox_messages";
DROP POLICY "catch_up_scheduler_select" ON "messaging"."outbox_messages";
REVOKE SELECT ("id", "workspace_id", "job_type", "idempotency_key", "status") ON TABLE "messaging"."jobs" FROM "docrelay_scheduler";
REVOKE SELECT ("workspace_id", "consumer", "message_id") ON TABLE "messaging"."inbox_messages" FROM "docrelay_scheduler";
REVOKE SELECT ("id", "workspace_id", "event_type", "status") ON TABLE "messaging"."outbox_messages" FROM "docrelay_scheduler";
ALTER POLICY "tenant_scope" ON "messaging"."jobs" TO PUBLIC;
ALTER POLICY "tenant_scope" ON "messaging"."inbox_messages" TO PUBLIC;
ALTER POLICY "tenant_scope" ON "messaging"."outbox_messages" TO PUBLIC;
