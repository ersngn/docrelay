-- U01 design §5.4 step 2 (ADR-016 Amendment A1; ADR-015 §9 amendment): the tenant policies of the three tables the scheduler
-- now reads name the runtime role instead of PUBLIC, so no tenant policy applies to any other role. No behaviour change:
-- docrelay_app is the only role with privileges on these tables until 011.
ALTER POLICY "tenant_scope" ON "messaging"."outbox_messages" TO "docrelay_app";
ALTER POLICY "tenant_scope" ON "messaging"."inbox_messages" TO "docrelay_app";
ALTER POLICY "tenant_scope" ON "messaging"."jobs" TO "docrelay_app";
