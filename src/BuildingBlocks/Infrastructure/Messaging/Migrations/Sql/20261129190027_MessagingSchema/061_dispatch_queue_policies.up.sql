ALTER TABLE "messaging"."dispatch_queue" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "messaging"."dispatch_queue" FORCE ROW LEVEL SECURITY;
CREATE POLICY "dispatch_enqueue" ON "messaging"."dispatch_queue" AS PERMISSIVE FOR INSERT TO "docrelay_app"
  WITH CHECK ("workspace_hint_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid AND "status" = 'queued'
              AND "lease_token" IS NULL AND "lease_until" IS NULL AND "attempt_count" = 0);
CREATE POLICY "dispatch_scheduler_select" ON "messaging"."dispatch_queue" AS PERMISSIVE FOR SELECT TO "docrelay_scheduler"
  USING ("status" IN ('queued', 'running', 'succeeded', 'dead', 'cancelled'));
CREATE POLICY "dispatch_scheduler_update" ON "messaging"."dispatch_queue" AS PERMISSIVE FOR UPDATE TO "docrelay_scheduler"
  USING ("status" IN ('queued', 'running'))
  WITH CHECK ("status" IN ('queued', 'running', 'succeeded', 'dead', 'cancelled') AND "attempt_count" <= "max_attempts");