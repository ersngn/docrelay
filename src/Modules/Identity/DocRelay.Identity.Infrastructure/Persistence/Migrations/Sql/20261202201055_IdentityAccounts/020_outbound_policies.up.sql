-- ADR-015 §3: ENABLE + FORCE RLS on the outbound queue and exactly these four single-role, single-command policies.
ALTER TABLE "identity"."outbound_messages" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "identity"."outbound_messages" FORCE ROW LEVEL SECURITY;
CREATE POLICY "outbound_self_insert" ON "identity"."outbound_messages" AS PERMISSIVE FOR INSERT TO "docrelay_control"
  WITH CHECK ("user_id" = NULLIF(current_setting('app.user_id', true), '')::uuid AND "status" = 'queued' AND "attempt_count" = 0);
CREATE POLICY "outbound_self_select" ON "identity"."outbound_messages" AS PERMISSIVE FOR SELECT TO "docrelay_control"
  USING ("user_id" = NULLIF(current_setting('app.user_id', true), '')::uuid);
CREATE POLICY "outbound_mailer_select" ON "identity"."outbound_messages" AS PERMISSIVE FOR SELECT TO "docrelay_mailer"
  USING ("status" IN ('queued', 'sending') AND "expires_at" > now());
CREATE POLICY "outbound_mailer_update" ON "identity"."outbound_messages" AS PERMISSIVE FOR UPDATE TO "docrelay_mailer"
  USING ("status" IN ('queued', 'sending') AND "expires_at" > now())
  WITH CHECK ("status" IN ('queued', 'sending', 'sent', 'dead'));
