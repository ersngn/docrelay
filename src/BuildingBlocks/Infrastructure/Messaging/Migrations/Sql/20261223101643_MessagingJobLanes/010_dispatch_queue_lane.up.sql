-- N01 design §4.6 (ADR-016 Amendment A2): the queue lane, metadata only. Existing pointers and inserts that do not name a lane stay
-- in 'default'. The queued index leads with the lane, so waiting email never slows the default lane's claim. The runtime role may
-- insert the lane and the scheduler may read it; nobody may change it. No policy changes.
ALTER TABLE "messaging"."dispatch_queue" ADD COLUMN "lane" varchar(16) NOT NULL DEFAULT 'default';
ALTER TABLE "messaging"."dispatch_queue" ADD CONSTRAINT "ck_dispatch_queue_lane" CHECK ("lane" IN ('default', 'email'));
DROP INDEX "messaging"."ix_dispatch_queue_queued";
CREATE INDEX "ix_dispatch_queue_queued" ON "messaging"."dispatch_queue" ("lane", "available_at", "id") WHERE "status" = 'queued';
GRANT INSERT ("lane") ON TABLE "messaging"."dispatch_queue" TO "docrelay_app";
GRANT SELECT ("lane") ON TABLE "messaging"."dispatch_queue" TO "docrelay_scheduler";
