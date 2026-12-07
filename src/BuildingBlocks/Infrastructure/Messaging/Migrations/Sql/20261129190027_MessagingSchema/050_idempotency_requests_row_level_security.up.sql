ALTER TABLE "messaging"."idempotency_requests" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "messaging"."idempotency_requests" FORCE ROW LEVEL SECURITY;
CREATE POLICY "tenant_scope" ON "messaging"."idempotency_requests" USING ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK ("workspace_id" = NULLIF(current_setting('app.workspace_id', true), '')::uuid);