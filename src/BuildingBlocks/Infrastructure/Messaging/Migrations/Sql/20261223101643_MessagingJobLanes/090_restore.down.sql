-- Refuses while a pointer outside the default lane is open: without the column an older Worker would claim it, find no handler and
-- end the job as dead (N01 design §9). Row security is forced for the owner too and gives it no policy here, so the owner would see
-- no row at all; FORCE is lifted for the check only, inside this transaction and under the table lock the ALTER takes. The column's
-- grants go with the column.
ALTER TABLE "messaging"."dispatch_queue" NO FORCE ROW LEVEL SECURITY;
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM "messaging"."dispatch_queue" WHERE "lane" <> 'default' AND "status" IN ('queued', 'running')) THEN
    RAISE EXCEPTION 'open pointers outside the default lane exist' USING ERRCODE = 'restrict_violation';
  END IF;
END $$;
ALTER TABLE "messaging"."dispatch_queue" FORCE ROW LEVEL SECURITY;
DROP INDEX "messaging"."ix_dispatch_queue_queued";
ALTER TABLE "messaging"."dispatch_queue" DROP COLUMN "lane";
CREATE INDEX "ix_dispatch_queue_queued" ON "messaging"."dispatch_queue" ("available_at", "id") WHERE "status" = 'queued';
