CREATE TABLE "messaging"."dispatch_queue" (
  "id" uuid NOT NULL,
  "workspace_hint_id" uuid NOT NULL,
  "job_id" uuid NOT NULL,
  "status" varchar(48) NOT NULL DEFAULT 'queued',
  "available_at" timestamptz NOT NULL DEFAULT now(),
  "lease_until" timestamptz,
  "lease_token" uuid,
  "attempt_count" integer NOT NULL DEFAULT 0,
  "max_attempts" integer NOT NULL DEFAULT 8,
  "created_at" timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT "pk_dispatch_queue" PRIMARY KEY ("id"),
  CONSTRAINT "uq_dispatch_queue_pointer" UNIQUE ("workspace_hint_id", "job_id"),
  CONSTRAINT "ck_dispatch_queue_id_uuidv7" CHECK (COALESCE(uuid_extract_version("id"), 0) = 7),
  CONSTRAINT "ck_dispatch_queue_status" CHECK ("status" IN ('queued', 'running', 'succeeded', 'dead', 'cancelled')),
  CONSTRAINT "ck_dispatch_queue_attempts" CHECK ("attempt_count" >= 0 AND "max_attempts" BETWEEN 1 AND 20),
  CONSTRAINT "ck_dispatch_queue_running_lease" CHECK ("status" <> 'running' OR ("lease_token" IS NOT NULL AND "lease_until" IS NOT NULL)),
  CONSTRAINT "ck_dispatch_queue_lease_only_running" CHECK ("status" = 'running' OR ("lease_token" IS NULL AND "lease_until" IS NULL)),
  CONSTRAINT "ck_dispatch_queue_queued_attempt_left" CHECK ("status" <> 'queued' OR "attempt_count" < "max_attempts"),
  CONSTRAINT "fk_dispatch_queue_job" FOREIGN KEY ("workspace_hint_id", "job_id") REFERENCES "messaging"."jobs" ("workspace_id", "id") ON DELETE RESTRICT,
  CONSTRAINT "fk_dispatch_queue_workspace" FOREIGN KEY ("workspace_hint_id") REFERENCES "workspace"."workspaces" ("id") ON DELETE RESTRICT
);
CREATE INDEX "ix_dispatch_queue_queued" ON "messaging"."dispatch_queue" ("available_at", "id") WHERE "status" = 'queued';
CREATE INDEX "ix_dispatch_queue_running" ON "messaging"."dispatch_queue" ("lease_until", "id") WHERE "status" = 'running';