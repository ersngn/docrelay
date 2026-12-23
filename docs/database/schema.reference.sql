-- DocRelay v0.1 | PostgreSQL 17+ reference DDL (W00 UUIDv7 CHECK uses uuid_extract_version) | EMPTY DB ONLY
-- Identity framework tables intentionally excluded: use Identity EF migrations.
-- Run as migration owner; no runtime grants included. Do not deploy unreviewed.
BEGIN;
CREATE SCHEMA IF NOT EXISTS identity;
CREATE SCHEMA IF NOT EXISTS workspace;
CREATE SCHEMA IF NOT EXISTS contacts;
CREATE SCHEMA IF NOT EXISTS templates;
CREATE SCHEMA IF NOT EXISTS collections;
CREATE SCHEMA IF NOT EXISTS access;
CREATE SCHEMA IF NOT EXISTS documents;
CREATE SCHEMA IF NOT EXISTS automation;
CREATE SCHEMA IF NOT EXISTS billing;
CREATE SCHEMA IF NOT EXISTS exports;
CREATE SCHEMA IF NOT EXISTS audit;
CREATE SCHEMA IF NOT EXISTS reporting;
CREATE SCHEMA IF NOT EXISTS messaging;

CREATE TABLE identity.sessions (
  id uuid NOT NULL,
  user_id uuid NOT NULL REFERENCES identity.users(id) ON DELETE RESTRICT,
  audience varchar(16) NOT NULL,
  secret_hash bytea NOT NULL,
  security_stamp_hash bytea NOT NULL,
  persistent boolean NOT NULL,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  last_seen_at timestamptz NOT NULL,
  expires_at timestamptz NOT NULL,
  revoked_at timestamptz,
  PRIMARY KEY (id),
  UNIQUE(secret_hash),
  CHECK (audience = 'business'),
  CHECK (octet_length(secret_hash) = 32),
  CHECK (octet_length(security_stamp_hash) = 32),
  CHECK (last_seen_at <= expires_at AND created_at < expires_at)
);

CREATE TABLE identity.platform_admins (
  id uuid NOT NULL,
  user_id uuid NOT NULL,
  role_code varchar(40) NOT NULL,
  revoked_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE(user_id,role_code)
);

-- ADR-015 Amendment A5 (I01-T02): append-only consent evidence. The Identity migration ConsentRecords is the source;
-- its grant script allows docrelay_control INSERT on the six columns other than recorded_at, and nothing else.
CREATE TABLE identity.consent_records (
  id uuid NOT NULL,
  user_id uuid NOT NULL,
  document varchar(48) NOT NULL,
  version varchar(40) NOT NULL,
  decision varchar(48) NOT NULL,
  locale varchar(10) NOT NULL,
  recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY (id),
  CHECK (COALESCE(uuid_extract_version(id), 0) = 7),
  CHECK (document IN ('terms','marketing')),
  CHECK ((document = 'terms' AND decision = 'accepted') OR (document = 'marketing' AND decision IN ('granted','withdrawn'))),
  CHECK (version ~ '^[A-Za-z0-9._-]{1,40}$'),
  CHECK (locale IN ('tr','en'))
);

-- ADR-015 Amendment A6 (I01-T03): shared per-client quota windows of the anonymous Identity operations. The Identity
-- migration RequestQuotas is the source; its grant script allows docrelay_control SELECT/INSERT on the four columns,
-- UPDATE on window_ends_at and permits_used, and DELETE; nothing else. No RLS; keyed hashes only, never an address.
CREATE TABLE identity.request_quotas (
  operation varchar(32) NOT NULL,
  partition_hash bytea NOT NULL,
  window_ends_at timestamptz NOT NULL,
  permits_used int NOT NULL,
  PRIMARY KEY (operation, partition_hash),
  CHECK (operation IN ('register','verify_email','resend_verification')),
  CHECK (octet_length(partition_hash) = 32),
  CHECK (permits_used BETWEEN 1 AND 1000001)
);
CREATE INDEX ix_request_quotas_window_ends_at ON identity.request_quotas (window_ends_at);

CREATE TABLE workspace.workspaces (
  id uuid NOT NULL,
  name varchar(160) NOT NULL,
  slug varchar(100) NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'active',
  locale varchar(10) NOT NULL,
  time_zone varchar(80) NOT NULL,
  billing_country char(2) NOT NULL,
  country_verified_at timestamptz,
  currency char(3) NOT NULL,
  region_code varchar(30) NOT NULL,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  CHECK (status IN ('active', 'suspended', 'deletion_pending', 'deleted')),
  CHECK (version>0),
  UNIQUE(slug),
  CHECK (version > 0)
);

CREATE TABLE workspace.memberships (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  user_id uuid NOT NULL,
  role varchar(48) NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'active',
  can_download boolean NOT NULL DEFAULT false,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (role IN ('owner', 'admin', 'member', 'viewer')),
  CHECK (status IN ('active', 'suspended', 'removed')),
  CHECK (version>0),
  UNIQUE(workspace_id,user_id)
);

-- W01 (ADR-015 §3/§5, A9): control-plane reservation of a workspace creation; not a tenant row (no workspace_id).
CREATE TABLE workspace.creation_requests (
  id uuid NOT NULL,
  user_id uuid NOT NULL,
  idempotency_key varchar(120) NOT NULL,
  request_hash bytea NOT NULL,
  created_workspace_id uuid NOT NULL,
  status varchar(16) NOT NULL DEFAULT 'pending',
  status_code smallint,
  lease_token uuid,
  lease_until timestamptz,
  expires_at timestamptz NOT NULL,
  completed_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (user_id, idempotency_key),
  UNIQUE (created_workspace_id),
  CHECK (status IN ('pending', 'completed', 'failed')),
  CHECK (status <> 'completed' OR (status_code = 201 AND completed_at IS NOT NULL)),
  CHECK (status <> 'pending' OR (lease_token IS NOT NULL AND lease_until IS NOT NULL)),
  CHECK (char_length(idempotency_key) BETWEEN 16 AND 120),
  CHECK (octet_length(request_hash) = 32)
);

CREATE TABLE workspace.invitations (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  email_normalized varchar(256) NOT NULL,
  role varchar(48) NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'pending',
  secret_hash bytea NOT NULL,
  key_version smallint NOT NULL,
  expires_at timestamptz NOT NULL,
  inviter_membership_id uuid NOT NULL,
  accepted_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (role IN ('owner', 'admin', 'member', 'viewer')),
  CHECK (status IN ('pending', 'accepted', 'revoked', 'expired')),
  UNIQUE(secret_hash)
);

CREATE TABLE workspace.settings (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  default_access_policy varchar(48) NOT NULL DEFAULT 'link_only',
  owner_mfa_required boolean NOT NULL DEFAULT false,
  retention_days integer,
  link_ttl_hours integer,
  locale varchar(10) NOT NULL,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (default_access_policy IN ('link_only', 'email_otp')),
  CHECK (version>0),
  UNIQUE(workspace_id),
  CHECK (retention_days IS NULL OR retention_days > 0),
  CHECK (link_ttl_hours IS NULL OR link_ttl_hours > 0)
);

CREATE TABLE workspace.privacy_requests (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  kind varchar(48) NOT NULL,
  status varchar(48) NOT NULL,
  subject_contact_id uuid,
  subject_user_id uuid,
  requested_by_membership_id uuid NOT NULL,
  reason_code varchar(80) NOT NULL,
  approved_at timestamptz,
  completed_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (kind IN ('export', 'erase', 'rectify')),
  CHECK (status IN ('requested', 'approved', 'processing', 'completed', 'denied', 'failed')),
  CHECK (version>0),
  CHECK (num_nonnulls(subject_contact_id,subject_user_id)=1)
);

CREATE TABLE workspace.legal_holds (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_id uuid NOT NULL,
  reason_code varchar(80) NOT NULL,
  placed_by_membership_id uuid NOT NULL,
  released_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id)
);

CREATE TABLE contacts.contacts (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  type varchar(48) NOT NULL,
  display_name varchar(200) NOT NULL,
  email varchar(256) NOT NULL,
  email_normalized varchar(256) NOT NULL,
  locale varchar(10) NOT NULL,
  external_ref varchar(120),
  search_key varchar(480) NOT NULL,
  archived_at timestamptz,
  version bigint NOT NULL,
  updated_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL,
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (type IN ('person', 'organization')),
  CHECK (version>0),
  CHECK (locale IN ('tr', 'en')),
  CHECK ((email COLLATE "C") ~ '^[!-~]+$'),
  CHECK (email_normalized = lower(email COLLATE "C"))
);

CREATE TABLE contacts.contact_groups (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  name varchar(120) NOT NULL,
  archived_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (version>0),
  UNIQUE(workspace_id,name)
);

CREATE TABLE contacts.group_members (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  group_id uuid NOT NULL,
  contact_id uuid NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,group_id,contact_id)
);

CREATE TABLE contacts.import_jobs (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  requested_by_membership_id uuid NOT NULL,
  status varchar(48) NOT NULL,
  source_file_id uuid,
  column_mapping jsonb NOT NULL DEFAULT '{}'::jsonb,
  total_rows integer NOT NULL DEFAULT 0,
  successful_rows integer NOT NULL DEFAULT 0,
  failed_rows integer NOT NULL DEFAULT 0,
  expires_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('draft', 'queued', 'running', 'completed', 'failed', 'cancelled')),
  CHECK (total_rows >= 0 AND successful_rows >= 0 AND failed_rows >= 0 AND successful_rows+failed_rows<=total_rows)
);

CREATE TABLE contacts.import_rows (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  import_job_id uuid NOT NULL,
  row_number integer NOT NULL,
  contact_id uuid,
  error_codes jsonb NOT NULL DEFAULT '[]'::jsonb,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,import_job_id,row_number),
  CHECK (row_number > 0)
);

CREATE TABLE templates.templates (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  name varchar(160) NOT NULL,
  status varchar(48) NOT NULL,
  current_published_version_id uuid,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('draft', 'published', 'archived')),
  CHECK (version>0)
);

CREATE TABLE templates.template_versions (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  template_id uuid NOT NULL,
  revision integer NOT NULL,
  status varchar(48) NOT NULL,
  name varchar(160) NOT NULL,
  description text,
  published_at timestamptz,
  configuration_version smallint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('draft', 'published', 'archived')),
  UNIQUE(workspace_id,template_id,revision),
  UNIQUE(workspace_id,template_id,id),
  CHECK (revision > 0)
);

CREATE TABLE templates.template_fields (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  template_version_id uuid NOT NULL,
  field_key varchar(80) NOT NULL,
  label varchar(160) NOT NULL,
  help_text text,
  type varchar(48) NOT NULL,
  is_required boolean NOT NULL DEFAULT true,
  position integer NOT NULL,
  config jsonb NOT NULL DEFAULT '{}'::jsonb,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (type IN ('file', 'short_text', 'long_text', 'number', 'date', 'single_choice')),
  UNIQUE(workspace_id,template_version_id,field_key),
  UNIQUE(workspace_id,template_version_id,position),
  CHECK (position >= 0 AND jsonb_typeof(config)='object')
);

CREATE TABLE collections.batches (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  name varchar(180) NOT NULL,
  status varchar(48) NOT NULL,
  template_snapshot jsonb NOT NULL,
  requested_by_membership_id uuid NOT NULL,
  idempotency_key varchar(120) NOT NULL,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('draft', 'queued', 'running', 'completed', 'partial_failed', 'failed', 'cancelled')),
  CHECK (version>0),
  UNIQUE(workspace_id,idempotency_key)
);

CREATE TABLE collections.collections (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  contact_id uuid NOT NULL,
  batch_id uuid,
  template_version_id uuid,
  assigned_membership_id uuid,
  created_by_membership_id uuid NOT NULL,
  name varchar(180) NOT NULL,
  message text,
  recipient_name varchar(200) NOT NULL,
  recipient_email varchar(256) NOT NULL,
  recipient_locale varchar(10) NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'draft',
  archived_from_status varchar(48),
  due_at timestamptz,
  time_zone varchar(80) NOT NULL,
  access_policy varchar(48) NOT NULL,
  link_epoch integer NOT NULL DEFAULT 0,
  activated_at timestamptz,
  completed_at timestamptz,
  cancelled_at timestamptz,
  archived_at timestamptz,
  retention_due_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('draft', 'active', 'completed', 'cancelled', 'archived')),
  CHECK (archived_from_status IN ('draft', 'active', 'completed', 'cancelled', 'archived')),
  CHECK (access_policy IN ('link_only', 'email_otp')),
  CHECK (version>0),
  CHECK (link_epoch >= 0 AND version > 0),
  CHECK ((status = 'archived' AND archived_from_status IS NOT NULL AND archived_from_status IN ('completed','cancelled') AND archived_at IS NOT NULL) OR (status <> 'archived' AND archived_from_status IS NULL AND archived_at IS NULL))
);

CREATE TABLE collections.batch_items (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  batch_id uuid NOT NULL,
  contact_id uuid NOT NULL,
  collection_id uuid,
  status varchar(48) NOT NULL,
  error_code varchar(80),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('pending', 'created', 'failed', 'skipped')),
  UNIQUE(workspace_id,batch_id,contact_id),
  UNIQUE(workspace_id,collection_id)
);

CREATE TABLE collections.requirements (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_id uuid NOT NULL,
  field_key varchar(80) NOT NULL,
  label varchar(160) NOT NULL,
  help_text text,
  type varchar(48) NOT NULL,
  is_required boolean NOT NULL DEFAULT true,
  position integer NOT NULL,
  config jsonb NOT NULL DEFAULT '{}'::jsonb,
  config_version smallint NOT NULL DEFAULT 1,
  status varchar(48) NOT NULL DEFAULT 'pending',
  current_submission_id uuid,
  not_applicable_reason text,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (type IN ('file', 'short_text', 'long_text', 'number', 'date', 'single_choice')),
  CHECK (status IN ('pending', 'uploaded', 'ready_for_review', 'accepted', 'rejected', 'not_applicable', 'quarantined')),
  CHECK (version>0),
  UNIQUE(workspace_id,collection_id,field_key),
  UNIQUE(workspace_id,collection_id,position),
  UNIQUE(workspace_id,collection_id,id),
  CHECK (position >= 0 AND jsonb_typeof(config)='object'),
  CHECK (status <> 'not_applicable' OR length(btrim(coalesce(not_applicable_reason,'')))>0)
);

CREATE TABLE collections.submissions (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  requirement_id uuid NOT NULL,
  attempt_no integer NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'draft',
  value_json jsonb,
  submitted_by_type varchar(48) NOT NULL,
  submitted_by_id uuid,
  finalized_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('draft', 'pending_scan', 'ready_for_review', 'accepted', 'rejected', 'quarantined', 'superseded', 'abandoned')),
  CHECK (submitted_by_type IN ('user', 'recipient', 'system', 'platform_admin')),
  CHECK (version>0),
  UNIQUE(workspace_id,requirement_id,attempt_no),
  UNIQUE(workspace_id,requirement_id,id),
  CHECK (attempt_no > 0)
);

CREATE TABLE collections.submission_files (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  submission_id uuid NOT NULL,
  file_object_id uuid NOT NULL,
  position integer NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,file_object_id),
  UNIQUE(workspace_id,submission_id,position),
  CHECK (position >= 0)
);

CREATE TABLE collections.reviews (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  requirement_id uuid NOT NULL,
  submission_id uuid NOT NULL,
  reviewer_membership_id uuid NOT NULL,
  decision varchar(48) NOT NULL,
  reason text,
  requirement_version bigint NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (decision IN ('accepted', 'rejected')),
  UNIQUE(workspace_id,submission_id),
  CHECK (decision <> 'rejected' OR length(btrim(coalesce(reason,'')))>0)
);

CREATE TABLE collections.state_history (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_id uuid NOT NULL,
  from_status varchar(48),
  to_status varchar(48) NOT NULL,
  actor_type varchar(48) NOT NULL,
  actor_id uuid,
  reason text,
  aggregate_version bigint NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (from_status IN ('draft', 'active', 'completed', 'cancelled', 'archived')),
  CHECK (to_status IN ('draft', 'active', 'completed', 'cancelled', 'archived')),
  CHECK (actor_type IN ('user', 'recipient', 'system', 'platform_admin')),
  UNIQUE(workspace_id,collection_id,aggregate_version)
);

CREATE TABLE access.recipient_links (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_id uuid NOT NULL,
  link_epoch integer NOT NULL,
  secret_hash bytea NOT NULL,
  key_version smallint NOT NULL,
  policy varchar(48) NOT NULL,
  expires_at timestamptz NOT NULL,
  revoked_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (policy IN ('link_only', 'email_otp')),
  UNIQUE(secret_hash),
  UNIQUE(workspace_id,collection_id,id),
  CHECK (link_epoch >= 0)
);

CREATE TABLE access.otp_challenges (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  link_id uuid NOT NULL,
  code_hash bytea NOT NULL,
  key_version smallint NOT NULL,
  attempt_count smallint NOT NULL DEFAULT 0,
  max_attempts smallint NOT NULL DEFAULT 5,
  expires_at timestamptz NOT NULL,
  consumed_at timestamptz,
  revoked_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (attempt_count >= 0 AND max_attempts > 0 AND attempt_count <= max_attempts)
);

CREATE TABLE access.recipient_sessions (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  link_id uuid NOT NULL,
  collection_id uuid NOT NULL,
  link_epoch integer NOT NULL,
  secret_hash bytea NOT NULL,
  key_version smallint NOT NULL,
  expires_at timestamptz NOT NULL,
  revoked_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(secret_hash)
);

CREATE TABLE documents.upload_sessions (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  submission_id uuid,
  purpose varchar(20) NOT NULL,
  actor_type varchar(48) NOT NULL,
  actor_id uuid NOT NULL,
  reservation_id uuid NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'reserved',
  staging_key text NOT NULL,
  expected_size bigint NOT NULL,
  expected_sha256 bytea NOT NULL,
  original_name varchar(255) NOT NULL,
  claimed_mime varchar(120) NOT NULL,
  expires_at timestamptz NOT NULL,
  finalized_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (actor_type IN ('user', 'recipient', 'system', 'platform_admin')),
  CHECK (status IN ('reserved', 'finalized', 'expired', 'aborted')),
  CHECK (version>0),
  UNIQUE(staging_key),
  CHECK (expected_size>0 AND octet_length(expected_sha256)=32),
  CHECK ((purpose='submission' AND submission_id IS NOT NULL) OR (purpose='contact_import' AND submission_id IS NULL))
);

CREATE TABLE documents.file_objects (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  upload_session_id uuid NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'pending_scan',
  original_name varchar(255) NOT NULL,
  size_bytes bigint NOT NULL,
  sha256 bytea NOT NULL,
  verified_mime varchar(120),
  staging_version text NOT NULL,
  clean_key text,
  clean_version text,
  quarantine_key text,
  quarantine_version text,
  deleted_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('pending_scan', 'clean', 'quarantined', 'scan_failed', 'deleted')),
  CHECK (version>0),
  UNIQUE(workspace_id,upload_session_id),
  CHECK (size_bytes>0 AND octet_length(sha256)=32),
  CHECK (status<>'clean' OR (clean_key IS NOT NULL AND clean_version IS NOT NULL AND verified_mime IS NOT NULL))
);

CREATE TABLE documents.scan_attempts (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  file_object_id uuid NOT NULL,
  attempt_no integer NOT NULL,
  scanned_version text NOT NULL,
  engine_version varchar(100) NOT NULL,
  signature_version varchar(100),
  result varchar(48) NOT NULL,
  error_code varchar(80),
  finished_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (result IN ('clean', 'infected', 'invalid', 'error')),
  UNIQUE(workspace_id,file_object_id,attempt_no),
  CHECK (attempt_no>0)
);

CREATE TABLE documents.deletion_tasks (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  file_object_id uuid NOT NULL,
  zone varchar(48) NOT NULL,
  object_key text NOT NULL,
  object_version text NOT NULL,
  status varchar(48) NOT NULL,
  attempts integer NOT NULL DEFAULT 0,
  completed_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (zone IN ('staging', 'clean', 'quarantine')),
  CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'dead', 'cancelled')),
  UNIQUE(workspace_id,zone,object_key,object_version)
);

CREATE TABLE automation.reminder_policies (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  name varchar(120) NOT NULL,
  enabled boolean NOT NULL DEFAULT true,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (version>0)
);

CREATE TABLE automation.reminder_rules (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  policy_id uuid NOT NULL,
  rule_key varchar(80) NOT NULL,
  offset_days integer NOT NULL,
  local_time time NOT NULL,
  position integer NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,policy_id,rule_key),
  UNIQUE(workspace_id,policy_id,position)
);

CREATE TABLE automation.collection_policies (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_id uuid NOT NULL,
  source_policy_id uuid,
  rules_snapshot jsonb NOT NULL,
  schedule_generation integer NOT NULL DEFAULT 1,
  enabled boolean NOT NULL DEFAULT true,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (version>0),
  UNIQUE(workspace_id,collection_id)
);

CREATE TABLE automation.reminder_schedules (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_policy_id uuid NOT NULL,
  schedule_generation integer NOT NULL,
  rule_key varchar(80) NOT NULL,
  due_at timestamptz NOT NULL,
  status varchar(48) NOT NULL,
  notification_id uuid,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'dead', 'cancelled')),
  UNIQUE(workspace_id,collection_policy_id,schedule_generation,rule_key)
);

CREATE TABLE automation.notifications (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_id uuid,
  kind varchar(48) NOT NULL,
  delivery_address varchar(256) NOT NULL,
  locale varchar(10) NOT NULL,
  status varchar(48) NOT NULL,
  dedup_key varchar(180) NOT NULL,
  protected_payload bytea,
  payload_expires_at timestamptz,
  last_error_code varchar(80),
  sent_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (COALESCE(uuid_extract_version(id)::int, 0) = 7),
  CHECK (kind IN ('invitation', 'reminder', 'correction', 'completion', 'team_invite')),
  CHECK (status IN ('queued', 'sending', 'sent', 'delivered', 'bounced', 'failed', 'suppressed', 'cancelled')),
  CHECK (locale IN ('tr', 'en')),
  CHECK ((status IN ('queued', 'sending')) = (protected_payload IS NOT NULL)),
  CHECK (protected_payload IS NULL OR payload_expires_at IS NOT NULL),
  CHECK (status NOT IN ('sent', 'delivered') OR (sent_at IS NOT NULL AND last_error_code IS NULL)),
  CHECK (status NOT IN ('failed', 'bounced') OR last_error_code IS NOT NULL),
  CHECK (last_error_code IS NULL OR (last_error_code COLLATE "C") ~ '^[a-z0-9_]{1,80}$'),
  UNIQUE(workspace_id,dedup_key)
);

CREATE TABLE automation.delivery_attempts (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  notification_id uuid NOT NULL,
  attempt_no integer NOT NULL,
  provider varchar(40) NOT NULL,
  provider_message_id varchar(180),
  status varchar(48) NOT NULL,
  error_code varchar(80),
  finished_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (COALESCE(uuid_extract_version(id)::int, 0) = 7),
  CHECK (attempt_no BETWEEN 1 AND 20),
  CHECK (status IN ('queued', 'sending', 'sent', 'delivered', 'bounced', 'failed', 'suppressed', 'cancelled')),
  CHECK ((status = 'sending') = (finished_at IS NULL)),
  CHECK (status <> 'failed' OR error_code IS NOT NULL),
  CHECK (error_code IS NULL OR (error_code COLLATE "C") ~ '^[a-z0-9_]{1,80}$'),
  UNIQUE(workspace_id,notification_id,attempt_no)
);

CREATE TABLE billing.plans (
  id uuid NOT NULL,
  code varchar(50) NOT NULL,
  name varchar(100) NOT NULL,
  active boolean NOT NULL DEFAULT true,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE(code)
);

CREATE TABLE billing.plan_versions (
  id uuid NOT NULL,
  plan_id uuid NOT NULL,
  revision integer NOT NULL,
  active_collection_limit integer NOT NULL,
  seat_limit integer NOT NULL,
  storage_limit_bytes bigint NOT NULL,
  features jsonb NOT NULL DEFAULT '{}'::jsonb,
  published_at timestamptz, -- B01: NULL = unpublished hypothesis; listed only when set and not in the future
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE(plan_id,revision),
  CHECK (revision>0 AND active_collection_limit>=0 AND seat_limit>=0 AND storage_limit_bytes>=0)
);

CREATE TABLE billing.prices (
  id uuid NOT NULL,
  plan_version_id uuid NOT NULL,
  region varchar(48) NOT NULL,
  currency char(3) NOT NULL,
  interval_code varchar(48) NOT NULL,
  amount_minor bigint NOT NULL,
  provider varchar(40),
  provider_price_id varchar(180),
  valid_from timestamptz NOT NULL,
  valid_to timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  CHECK (region IN ('tr', 'global')),
  CHECK (interval_code IN ('monthly', 'yearly')),
  CHECK (amount_minor>=0 AND (valid_to IS NULL OR valid_to>valid_from)),
  CHECK ((region='tr' AND currency='TRY') OR (region='global' AND currency='USD'))
);

CREATE TABLE billing.subscriptions (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  price_id uuid NOT NULL,
  status varchar(48) NOT NULL,
  provider varchar(40) NOT NULL,
  provider_subscription_id varchar(180),
  period_start timestamptz NOT NULL,
  period_end timestamptz NOT NULL,
  trial_end timestamptz,
  grace_until timestamptz,
  cancel_at_period_end boolean NOT NULL DEFAULT false,
  ended_at timestamptz,
  provider_updated_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('trialing', 'active', 'past_due', 'suspended', 'cancelled', 'expired')),
  CHECK (version>0),
  UNIQUE(provider,provider_subscription_id),
  CHECK (period_end>period_start)
);

CREATE TABLE billing.entitlements (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  subscription_id uuid NOT NULL,
  plan_version_id uuid NOT NULL,
  active_collection_limit integer NOT NULL,
  seat_limit integer NOT NULL,
  storage_limit_bytes bigint NOT NULL,
  features jsonb NOT NULL,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (version>0),
  UNIQUE(workspace_id),
  CHECK (active_collection_limit>=0 AND seat_limit>=0 AND storage_limit_bytes>=0)
);

CREATE TABLE billing.usage_accounts (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  dimension varchar(48) NOT NULL,
  committed bigint NOT NULL DEFAULT 0,
  reserved bigint NOT NULL DEFAULT 0,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (dimension IN ('active_collections', 'seats', 'storage_bytes')),
  CHECK (version>0),
  UNIQUE(workspace_id,dimension),
  CHECK (committed>=0 AND reserved>=0)
);

CREATE TABLE billing.usage_reservations (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  usage_account_id uuid NOT NULL,
  resource_id uuid NOT NULL,
  idempotency_key varchar(180) NOT NULL,
  admission varchar(48) NOT NULL,
  quantity bigint NOT NULL,
  status varchar(48) NOT NULL,
  expires_at timestamptz,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('reserved', 'committed', 'released', 'expired')),
  CHECK (admission IN ('new_start', 'existing_delivery')),
  CHECK (version>0),
  UNIQUE(workspace_id,idempotency_key),
  CHECK (quantity>0)
);

CREATE TABLE billing.usage_ledger (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  usage_account_id uuid NOT NULL,
  reservation_id uuid,
  operation_key varchar(180) NOT NULL,
  committed_delta bigint NOT NULL,
  reserved_delta bigint NOT NULL,
  reason_code varchar(80) NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,operation_key),
  CHECK (committed_delta<>0 OR reserved_delta<>0)
);

CREATE TABLE billing.webhook_events (
  id uuid NOT NULL,
  provider varchar(40) NOT NULL,
  provider_event_id varchar(180) NOT NULL,
  workspace_hint_id uuid,
  status varchar(48) NOT NULL,
  payload_protected bytea,
  payload_expires_at timestamptz,
  occurred_at timestamptz,
  processed_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  CHECK (status IN ('received', 'processing', 'processed', 'failed', 'dead')),
  UNIQUE(provider,provider_event_id)
);

CREATE TABLE billing.invoices (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  subscription_id uuid NOT NULL,
  provider varchar(40) NOT NULL,
  provider_invoice_id varchar(180) NOT NULL,
  currency char(3) NOT NULL,
  total_minor bigint NOT NULL,
  status_code varchar(40) NOT NULL,
  issued_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(provider,provider_invoice_id),
  CHECK (total_minor>=0)
);

CREATE TABLE exports.export_jobs (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  requested_by_membership_id uuid NOT NULL,
  collection_id uuid,
  batch_id uuid,
  status varchar(48) NOT NULL,
  idempotency_key varchar(120) NOT NULL,
  expires_at timestamptz NOT NULL,
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('queued', 'running', 'ready', 'failed', 'expired', 'revoked')),
  CHECK (version>0),
  UNIQUE(workspace_id,idempotency_key),
  CHECK (num_nonnulls(collection_id,batch_id)=1)
);

CREATE TABLE exports.export_items (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  export_job_id uuid NOT NULL,
  file_object_id uuid NOT NULL,
  object_version text NOT NULL,
  safe_path text NOT NULL,
  size_bytes bigint NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,export_job_id,safe_path),
  CHECK (size_bytes>0)
);

CREATE TABLE exports.export_artifacts (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  export_job_id uuid NOT NULL,
  object_key text NOT NULL,
  object_version text NOT NULL,
  size_bytes bigint NOT NULL,
  sha256 bytea NOT NULL,
  expires_at timestamptz NOT NULL,
  deleted_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,export_job_id),
  CHECK (size_bytes>0 AND octet_length(sha256)=32)
);

CREATE TABLE audit.audit_events (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  source_event_id uuid NOT NULL,
  actor_type varchar(48) NOT NULL,
  actor_id uuid,
  action_code varchar(100) NOT NULL,
  resource_type varchar(80) NOT NULL,
  resource_id uuid,
  outcome varchar(30) NOT NULL,
  reason_code varchar(100),
  correlation_id uuid NOT NULL,
  occurred_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (COALESCE(uuid_extract_version(id)::int, 0) = 7),
  CHECK (actor_type IN ('user', 'recipient', 'system', 'platform_admin')),
  CHECK ((action_code COLLATE "C") ~ '^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$'),
  CHECK ((resource_type COLLATE "C") ~ '^[a-z][a-z0-9_-]*$'),
  CHECK (outcome IN ('success', 'denied', 'failure')),
  CHECK (reason_code IS NULL OR (outcome <> 'success' AND (reason_code COLLATE "C") ~ '^[a-z][a-z0-9_.]*$'))
);

CREATE TABLE audit.admin_events (
  id uuid NOT NULL,
  admin_user_id uuid NOT NULL,
  workspace_hint_id uuid,
  operation_code varchar(100) NOT NULL,
  ticket_ref varchar(120),
  outcome varchar(30) NOT NULL,
  correlation_id uuid NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id)
);

CREATE TABLE reporting.collection_projections (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  collection_id uuid NOT NULL,
  status varchar(48) NOT NULL,
  assignee_id uuid,
  due_at timestamptz,
  required_count integer NOT NULL,
  accepted_count integer NOT NULL,
  recipient_action_count integer NOT NULL,
  review_count integer NOT NULL,
  source_version bigint NOT NULL,
  updated_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('draft', 'active', 'completed', 'cancelled', 'archived')),
  UNIQUE(workspace_id,collection_id),
  CHECK (required_count>=0 AND accepted_count BETWEEN 0 AND required_count AND recipient_action_count>=0 AND review_count>=0)
);

CREATE TABLE reporting.daily_metrics (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  metric_date date NOT NULL,
  completed_collections integer NOT NULL DEFAULT 0,
  manual_followups integer NOT NULL DEFAULT 0,
  submission_attempts integer NOT NULL DEFAULT 0,
  first_pass_accepted integer NOT NULL DEFAULT 0,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,metric_date),
  CHECK (completed_collections>=0 AND manual_followups>=0 AND submission_attempts>=0 AND first_pass_accepted>=0)
);

CREATE TABLE messaging.outbox_messages (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  event_type varchar(120) NOT NULL,
  schema_version smallint NOT NULL DEFAULT 1,
  aggregate_id uuid NOT NULL,
  aggregate_version bigint NOT NULL,
  correlation_id uuid NOT NULL,
  payload jsonb NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'pending',
  available_at timestamptz NOT NULL DEFAULT now(),
  published_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('pending', 'processing', 'published', 'dead'))
);

CREATE TABLE messaging.inbox_messages (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  consumer varchar(100) NOT NULL,
  message_id uuid NOT NULL,
  processed_at timestamptz NOT NULL DEFAULT now(),
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,consumer,message_id)
);

CREATE TABLE messaging.jobs (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  job_type varchar(100) NOT NULL,
  resource_id uuid NOT NULL,
  idempotency_key varchar(180) NOT NULL,
  payload jsonb NOT NULL DEFAULT '{}'::jsonb,
  status varchar(48) NOT NULL DEFAULT 'queued',
  last_error_code varchar(80),
  attempt_fence integer NOT NULL DEFAULT 0, -- ADR-016 §2a: scheduler attempt fence, monotonic; not the concurrency version
  version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'dead', 'cancelled')),
  CHECK (attempt_fence >= 0),
  CHECK (version>0),
  UNIQUE(workspace_id,idempotency_key)
);

CREATE TABLE messaging.dispatch_queue (
  id uuid NOT NULL,
  workspace_hint_id uuid NOT NULL,
  job_id uuid NOT NULL,
  status varchar(48) NOT NULL DEFAULT 'queued',
  available_at timestamptz NOT NULL,
  lease_until timestamptz,
  lease_token uuid,
  attempt_count integer NOT NULL DEFAULT 0,
  max_attempts integer NOT NULL DEFAULT 8,
  created_at timestamptz NOT NULL DEFAULT now(),
  lane varchar(16) NOT NULL DEFAULT 'default',
  PRIMARY KEY (id),
  CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'dead', 'cancelled')),
  UNIQUE(workspace_hint_id,job_id),
  CHECK (attempt_count>=0 AND max_attempts>0),
  CHECK (lane IN ('default', 'email'))
);

CREATE TABLE messaging.idempotency_requests (
  id uuid NOT NULL,
  workspace_id uuid NOT NULL,
  actor_scope_hash bytea NOT NULL,
  operation varchar(100) NOT NULL,
  idempotency_key varchar(120) NOT NULL,
  request_hash bytea NOT NULL,
  resource_id uuid,
  status_code integer,
  expires_at timestamptz NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (id),
  UNIQUE (workspace_id,id),
  UNIQUE(workspace_id,actor_scope_hash,operation,idempotency_key)
);
CREATE INDEX ix_identity_sessions_1 ON identity.sessions (user_id,expires_at);
ALTER TABLE workspace.workspaces ENABLE ROW LEVEL SECURITY;
ALTER TABLE workspace.workspaces FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON workspace.workspaces USING (id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE workspace.memberships ADD CONSTRAINT fk_workspace_memberships_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_workspace_memberships_1 ON workspace.memberships (workspace_id,role,status);
ALTER TABLE workspace.memberships ENABLE ROW LEVEL SECURITY;
ALTER TABLE workspace.memberships FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON workspace.memberships USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE workspace.invitations ADD CONSTRAINT fk_workspace_invitations_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE workspace.invitations ADD CONSTRAINT fk_workspace_invitations_inviter_membership_id FOREIGN KEY (workspace_id,inviter_membership_id) REFERENCES workspace.memberships(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_workspace_invitations_1 ON workspace.invitations (workspace_id,email_normalized) WHERE status = 'pending';
ALTER TABLE workspace.invitations ENABLE ROW LEVEL SECURITY;
ALTER TABLE workspace.invitations FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON workspace.invitations USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE workspace.settings ADD CONSTRAINT fk_workspace_settings_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE workspace.settings ENABLE ROW LEVEL SECURITY;
ALTER TABLE workspace.settings FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON workspace.settings USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE workspace.privacy_requests ADD CONSTRAINT fk_workspace_privacy_requests_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE workspace.privacy_requests ADD CONSTRAINT fk_workspace_privacy_requests_requested_by_membership_id FOREIGN KEY (workspace_id,requested_by_membership_id) REFERENCES workspace.memberships(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_workspace_privacy_requests_1 ON workspace.privacy_requests (workspace_id,status,created_at);
ALTER TABLE workspace.privacy_requests ENABLE ROW LEVEL SECURITY;
ALTER TABLE workspace.privacy_requests FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON workspace.privacy_requests USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE workspace.legal_holds ADD CONSTRAINT fk_workspace_legal_holds_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE workspace.legal_holds ADD CONSTRAINT fk_workspace_legal_holds_placed_by_membership_id FOREIGN KEY (workspace_id,placed_by_membership_id) REFERENCES workspace.memberships(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_workspace_legal_holds_1 ON workspace.legal_holds (workspace_id,collection_id) WHERE released_at IS NULL;
ALTER TABLE workspace.legal_holds ENABLE ROW LEVEL SECURITY;
ALTER TABLE workspace.legal_holds FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON workspace.legal_holds USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE contacts.contacts ADD CONSTRAINT fk_contacts_contacts_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_contacts_contacts_1 ON contacts.contacts (workspace_id,email_normalized);
CREATE INDEX ix_contacts_contacts_2 ON contacts.contacts (workspace_id,updated_at DESC,id DESC);
CREATE UNIQUE INDEX uq_contacts_contacts_active_email ON contacts.contacts (workspace_id,email_normalized) WHERE archived_at IS NULL;
ALTER TABLE contacts.contacts ENABLE ROW LEVEL SECURITY;
ALTER TABLE contacts.contacts FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON contacts.contacts USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE contacts.contact_groups ADD CONSTRAINT fk_contacts_contact_groups_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE contacts.contact_groups ENABLE ROW LEVEL SECURITY;
ALTER TABLE contacts.contact_groups FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON contacts.contact_groups USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE contacts.group_members ADD CONSTRAINT fk_contacts_group_members_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE contacts.group_members ADD CONSTRAINT fk_contacts_group_members_group_id FOREIGN KEY (workspace_id,group_id) REFERENCES contacts.contact_groups(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE contacts.group_members ADD CONSTRAINT fk_contacts_group_members_contact_id FOREIGN KEY (workspace_id,contact_id) REFERENCES contacts.contacts(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_contacts_group_members_1 ON contacts.group_members (workspace_id,contact_id);
ALTER TABLE contacts.group_members ENABLE ROW LEVEL SECURITY;
ALTER TABLE contacts.group_members FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON contacts.group_members USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE contacts.import_jobs ADD CONSTRAINT fk_contacts_import_jobs_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_contacts_import_jobs_1 ON contacts.import_jobs (workspace_id,status,created_at);
ALTER TABLE contacts.import_jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE contacts.import_jobs FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON contacts.import_jobs USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE contacts.import_rows ADD CONSTRAINT fk_contacts_import_rows_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE contacts.import_rows ADD CONSTRAINT fk_contacts_import_rows_import_job_id FOREIGN KEY (workspace_id,import_job_id) REFERENCES contacts.import_jobs(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE contacts.import_rows ADD CONSTRAINT fk_contacts_import_rows_contact_id FOREIGN KEY (workspace_id,contact_id) REFERENCES contacts.contacts(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE contacts.import_rows ENABLE ROW LEVEL SECURITY;
ALTER TABLE contacts.import_rows FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON contacts.import_rows USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE templates.templates ADD CONSTRAINT fk_templates_templates_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE templates.templates ADD CONSTRAINT fk_templates_templates_current_published_version_id FOREIGN KEY (workspace_id,id,current_published_version_id) REFERENCES templates.template_versions(workspace_id,template_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_templates_templates_1 ON templates.templates (workspace_id,status,updated_at DESC,id DESC);
ALTER TABLE templates.templates ENABLE ROW LEVEL SECURITY;
ALTER TABLE templates.templates FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON templates.templates USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE templates.template_versions ADD CONSTRAINT fk_templates_template_versions_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE templates.template_versions ADD CONSTRAINT fk_templates_template_versions_template_id FOREIGN KEY (workspace_id,template_id) REFERENCES templates.templates(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_templates_template_versions_1 ON templates.template_versions (workspace_id,template_id,status);
ALTER TABLE templates.template_versions ENABLE ROW LEVEL SECURITY;
ALTER TABLE templates.template_versions FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON templates.template_versions USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE templates.template_fields ADD CONSTRAINT fk_templates_template_fields_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE templates.template_fields ADD CONSTRAINT fk_templates_template_fields_template_version_id FOREIGN KEY (workspace_id,template_version_id) REFERENCES templates.template_versions(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE templates.template_fields ENABLE ROW LEVEL SECURITY;
ALTER TABLE templates.template_fields FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON templates.template_fields USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.batches ADD CONSTRAINT fk_collections_batches_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_collections_batches_1 ON collections.batches (workspace_id,status,created_at);
ALTER TABLE collections.batches ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.batches FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.batches USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.collections ADD CONSTRAINT fk_collections_collections_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE collections.collections ADD CONSTRAINT fk_collections_collections_batch_id FOREIGN KEY (workspace_id,batch_id) REFERENCES collections.batches(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_collections_collections_1 ON collections.collections (workspace_id,status,due_at,id);
CREATE INDEX ix_collections_collections_2 ON collections.collections (workspace_id,assigned_membership_id,updated_at DESC,id DESC);
CREATE INDEX ix_collections_collections_3 ON collections.collections (workspace_id,contact_id,updated_at DESC,id DESC);
CREATE INDEX ix_collections_collections_4 ON collections.collections (workspace_id,batch_id);
CREATE INDEX ix_collections_collections_5 ON collections.collections (workspace_id,retention_due_at) WHERE retention_due_at IS NOT NULL;
ALTER TABLE collections.collections ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.collections FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.collections USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.batch_items ADD CONSTRAINT fk_collections_batch_items_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE collections.batch_items ADD CONSTRAINT fk_collections_batch_items_batch_id FOREIGN KEY (workspace_id,batch_id) REFERENCES collections.batches(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE collections.batch_items ADD CONSTRAINT fk_collections_batch_items_collection_id FOREIGN KEY (workspace_id,collection_id) REFERENCES collections.collections(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE collections.batch_items ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.batch_items FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.batch_items USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.requirements ADD CONSTRAINT fk_collections_requirements_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE collections.requirements ADD CONSTRAINT fk_collections_requirements_collection_id FOREIGN KEY (workspace_id,collection_id) REFERENCES collections.collections(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE collections.requirements ADD CONSTRAINT fk_collections_requirements_current_submission_id FOREIGN KEY (workspace_id,id,current_submission_id) REFERENCES collections.submissions(workspace_id,requirement_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_collections_requirements_1 ON collections.requirements (workspace_id,collection_id,status);
CREATE INDEX ix_collections_requirements_2 ON collections.requirements (workspace_id,status,updated_at,id);
ALTER TABLE collections.requirements ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.requirements FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.requirements USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.submissions ADD CONSTRAINT fk_collections_submissions_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE collections.submissions ADD CONSTRAINT fk_collections_submissions_requirement_id FOREIGN KEY (workspace_id,requirement_id) REFERENCES collections.requirements(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_collections_submissions_1 ON collections.submissions (workspace_id,requirement_id,created_at DESC);
CREATE INDEX ix_collections_submissions_2 ON collections.submissions (workspace_id,status,updated_at,id);
ALTER TABLE collections.submissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.submissions FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.submissions USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.submission_files ADD CONSTRAINT fk_collections_submission_files_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE collections.submission_files ADD CONSTRAINT fk_collections_submission_files_submission_id FOREIGN KEY (workspace_id,submission_id) REFERENCES collections.submissions(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE collections.submission_files ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.submission_files FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.submission_files USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.reviews ADD CONSTRAINT fk_collections_reviews_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE collections.reviews ADD CONSTRAINT fk_collections_reviews_requirement_id FOREIGN KEY (workspace_id,requirement_id) REFERENCES collections.requirements(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE collections.reviews ADD CONSTRAINT fk_collections_reviews_submission_id FOREIGN KEY (workspace_id,requirement_id,submission_id) REFERENCES collections.submissions(workspace_id,requirement_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_collections_reviews_1 ON collections.reviews (workspace_id,requirement_id,created_at DESC);
ALTER TABLE collections.reviews ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.reviews FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.reviews USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE collections.state_history ADD CONSTRAINT fk_collections_state_history_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE collections.state_history ADD CONSTRAINT fk_collections_state_history_collection_id FOREIGN KEY (workspace_id,collection_id) REFERENCES collections.collections(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE collections.state_history ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.state_history FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON collections.state_history USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE access.recipient_links ADD CONSTRAINT fk_access_recipient_links_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_access_recipient_links_1 ON access.recipient_links (workspace_id,collection_id,expires_at);
ALTER TABLE access.recipient_links ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.recipient_links FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON access.recipient_links USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE access.otp_challenges ADD CONSTRAINT fk_access_otp_challenges_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE access.otp_challenges ADD CONSTRAINT fk_access_otp_challenges_link_id FOREIGN KEY (workspace_id,link_id) REFERENCES access.recipient_links(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_access_otp_challenges_1 ON access.otp_challenges (workspace_id,link_id,created_at DESC);
ALTER TABLE access.otp_challenges ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.otp_challenges FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON access.otp_challenges USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE access.recipient_sessions ADD CONSTRAINT fk_access_recipient_sessions_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE access.recipient_sessions ADD CONSTRAINT fk_access_recipient_sessions_link_id FOREIGN KEY (workspace_id,collection_id,link_id) REFERENCES access.recipient_links(workspace_id,collection_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_access_recipient_sessions_1 ON access.recipient_sessions (workspace_id,collection_id,expires_at);
ALTER TABLE access.recipient_sessions ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.recipient_sessions FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON access.recipient_sessions USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE documents.upload_sessions ADD CONSTRAINT fk_documents_upload_sessions_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_documents_upload_sessions_1 ON documents.upload_sessions (workspace_id,status,expires_at);
ALTER TABLE documents.upload_sessions ENABLE ROW LEVEL SECURITY;
ALTER TABLE documents.upload_sessions FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON documents.upload_sessions USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE documents.file_objects ADD CONSTRAINT fk_documents_file_objects_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE documents.file_objects ADD CONSTRAINT fk_documents_file_objects_upload_session_id FOREIGN KEY (workspace_id,upload_session_id) REFERENCES documents.upload_sessions(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_documents_file_objects_1 ON documents.file_objects (workspace_id,status,created_at);
ALTER TABLE documents.file_objects ENABLE ROW LEVEL SECURITY;
ALTER TABLE documents.file_objects FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON documents.file_objects USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE documents.scan_attempts ADD CONSTRAINT fk_documents_scan_attempts_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE documents.scan_attempts ADD CONSTRAINT fk_documents_scan_attempts_file_object_id FOREIGN KEY (workspace_id,file_object_id) REFERENCES documents.file_objects(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE documents.scan_attempts ENABLE ROW LEVEL SECURITY;
ALTER TABLE documents.scan_attempts FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON documents.scan_attempts USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE documents.deletion_tasks ADD CONSTRAINT fk_documents_deletion_tasks_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE documents.deletion_tasks ADD CONSTRAINT fk_documents_deletion_tasks_file_object_id FOREIGN KEY (workspace_id,file_object_id) REFERENCES documents.file_objects(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_documents_deletion_tasks_1 ON documents.deletion_tasks (workspace_id,status,created_at);
ALTER TABLE documents.deletion_tasks ENABLE ROW LEVEL SECURITY;
ALTER TABLE documents.deletion_tasks FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON documents.deletion_tasks USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE automation.reminder_policies ADD CONSTRAINT fk_automation_reminder_policies_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE automation.reminder_policies ENABLE ROW LEVEL SECURITY;
ALTER TABLE automation.reminder_policies FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON automation.reminder_policies USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE automation.reminder_rules ADD CONSTRAINT fk_automation_reminder_rules_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE automation.reminder_rules ADD CONSTRAINT fk_automation_reminder_rules_policy_id FOREIGN KEY (workspace_id,policy_id) REFERENCES automation.reminder_policies(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE automation.reminder_rules ENABLE ROW LEVEL SECURITY;
ALTER TABLE automation.reminder_rules FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON automation.reminder_rules USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE automation.collection_policies ADD CONSTRAINT fk_automation_collection_policies_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE automation.collection_policies ADD CONSTRAINT fk_automation_collection_policies_source_policy_id FOREIGN KEY (workspace_id,source_policy_id) REFERENCES automation.reminder_policies(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE automation.collection_policies ENABLE ROW LEVEL SECURITY;
ALTER TABLE automation.collection_policies FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON automation.collection_policies USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE automation.reminder_schedules ADD CONSTRAINT fk_automation_reminder_schedules_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE automation.reminder_schedules ADD CONSTRAINT fk_automation_reminder_schedules_collection_policy_id FOREIGN KEY (workspace_id,collection_policy_id) REFERENCES automation.collection_policies(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE automation.reminder_schedules ADD CONSTRAINT fk_automation_reminder_schedules_notification_id FOREIGN KEY (workspace_id,notification_id) REFERENCES automation.notifications(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_automation_reminder_schedules_1 ON automation.reminder_schedules (due_at,id) WHERE status='queued';
CREATE INDEX ix_automation_reminder_schedules_2 ON automation.reminder_schedules (workspace_id,collection_policy_id,status);
ALTER TABLE automation.reminder_schedules ENABLE ROW LEVEL SECURITY;
ALTER TABLE automation.reminder_schedules FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON automation.reminder_schedules USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE automation.notifications ADD CONSTRAINT fk_automation_notifications_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_automation_notifications_1 ON automation.notifications (workspace_id,status,created_at);
-- N01: docrelay_app only: SELECT, an 11-column INSERT (no sent_at, no created_at) and UPDATE (status, protected_payload,
-- last_error_code, sent_at); no DELETE (migration 20261223133452_Notifications).
ALTER TABLE automation.notifications ENABLE ROW LEVEL SECURITY;
ALTER TABLE automation.notifications FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON automation.notifications USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE automation.delivery_attempts ADD CONSTRAINT fk_automation_delivery_attempts_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE automation.delivery_attempts ADD CONSTRAINT fk_automation_delivery_attempts_notification_id FOREIGN KEY (workspace_id,notification_id) REFERENCES automation.notifications(workspace_id,id) ON DELETE RESTRICT;
-- N01 (design N01 §4.3): at most one possibly accepted submission per notification.
CREATE UNIQUE INDEX uq_delivery_attempts_possible_acceptance ON automation.delivery_attempts (workspace_id,notification_id) WHERE status <> 'failed' OR error_code = 'outcome_unknown';
-- Not created yet: N03 adds it with the provider webhook (SMTP has no provider message id).
CREATE INDEX ix_automation_delivery_attempts_1 ON automation.delivery_attempts (workspace_id,provider,provider_message_id);
-- N01: docrelay_app only: SELECT, a 9-column INSERT (no created_at) and UPDATE (status, error_code, finished_at); no DELETE
-- (migration 20261223133452_Notifications).
ALTER TABLE automation.delivery_attempts ENABLE ROW LEVEL SECURITY;
ALTER TABLE automation.delivery_attempts FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON automation.delivery_attempts USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE billing.plan_versions ADD CONSTRAINT fk_billing_plan_versions_plan_id FOREIGN KEY (plan_id) REFERENCES billing.plans(id) ON DELETE RESTRICT;
ALTER TABLE billing.prices ADD CONSTRAINT fk_billing_prices_plan_version_id FOREIGN KEY (plan_version_id) REFERENCES billing.plan_versions(id) ON DELETE RESTRICT;
CREATE INDEX ix_billing_prices_1 ON billing.prices (plan_version_id,region,interval_code,valid_from DESC);
ALTER TABLE billing.subscriptions ADD CONSTRAINT fk_billing_subscriptions_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE billing.subscriptions ADD CONSTRAINT fk_billing_subscriptions_price_id FOREIGN KEY (price_id) REFERENCES billing.prices(id) ON DELETE RESTRICT;
CREATE UNIQUE INDEX ix_billing_subscriptions_1 ON billing.subscriptions (workspace_id) WHERE ended_at IS NULL;
-- B01 (ADR-015 A10, design B01 §5.2): one internal trial per workspace, ever.
CREATE UNIQUE INDEX ux_billing_subscriptions_internal_trial ON billing.subscriptions (workspace_id) WHERE provider = 'docrelay';
ALTER TABLE billing.subscriptions ENABLE ROW LEVEL SECURITY;
ALTER TABLE billing.subscriptions FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON billing.subscriptions USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE billing.entitlements ADD CONSTRAINT fk_billing_entitlements_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE billing.entitlements ADD CONSTRAINT fk_billing_entitlements_subscription_id FOREIGN KEY (workspace_id,subscription_id) REFERENCES billing.subscriptions(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE billing.entitlements ADD CONSTRAINT fk_billing_entitlements_plan_version_id FOREIGN KEY (plan_version_id) REFERENCES billing.plan_versions(id) ON DELETE RESTRICT;
ALTER TABLE billing.entitlements ENABLE ROW LEVEL SECURITY;
ALTER TABLE billing.entitlements FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON billing.entitlements USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE billing.usage_accounts ADD CONSTRAINT fk_billing_usage_accounts_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE billing.usage_accounts ENABLE ROW LEVEL SECURITY;
ALTER TABLE billing.usage_accounts FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON billing.usage_accounts USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE billing.usage_reservations ADD CONSTRAINT fk_billing_usage_reservations_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE billing.usage_reservations ADD CONSTRAINT fk_billing_usage_reservations_usage_account_id FOREIGN KEY (workspace_id,usage_account_id) REFERENCES billing.usage_accounts(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_billing_usage_reservations_1 ON billing.usage_reservations (workspace_id,status,expires_at);
ALTER TABLE billing.usage_reservations ENABLE ROW LEVEL SECURITY;
ALTER TABLE billing.usage_reservations FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON billing.usage_reservations USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE billing.usage_ledger ADD CONSTRAINT fk_billing_usage_ledger_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE billing.usage_ledger ADD CONSTRAINT fk_billing_usage_ledger_usage_account_id FOREIGN KEY (workspace_id,usage_account_id) REFERENCES billing.usage_accounts(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE billing.usage_ledger ADD CONSTRAINT fk_billing_usage_ledger_reservation_id FOREIGN KEY (workspace_id,reservation_id) REFERENCES billing.usage_reservations(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE billing.usage_ledger ENABLE ROW LEVEL SECURITY;
ALTER TABLE billing.usage_ledger FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON billing.usage_ledger USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
CREATE INDEX ix_billing_webhook_events_1 ON billing.webhook_events (status,created_at);
ALTER TABLE billing.invoices ADD CONSTRAINT fk_billing_invoices_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE billing.invoices ADD CONSTRAINT fk_billing_invoices_subscription_id FOREIGN KEY (workspace_id,subscription_id) REFERENCES billing.subscriptions(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE billing.invoices ENABLE ROW LEVEL SECURITY;
ALTER TABLE billing.invoices FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON billing.invoices USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE exports.export_jobs ADD CONSTRAINT fk_exports_export_jobs_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_exports_export_jobs_1 ON exports.export_jobs (workspace_id,status,created_at);
ALTER TABLE exports.export_jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE exports.export_jobs FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON exports.export_jobs USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE exports.export_items ADD CONSTRAINT fk_exports_export_items_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE exports.export_items ADD CONSTRAINT fk_exports_export_items_export_job_id FOREIGN KEY (workspace_id,export_job_id) REFERENCES exports.export_jobs(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE exports.export_items ENABLE ROW LEVEL SECURITY;
ALTER TABLE exports.export_items FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON exports.export_items USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE exports.export_artifacts ADD CONSTRAINT fk_exports_export_artifacts_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE exports.export_artifacts ADD CONSTRAINT fk_exports_export_artifacts_export_job_id FOREIGN KEY (workspace_id,export_job_id) REFERENCES exports.export_jobs(workspace_id,id) ON DELETE RESTRICT;
ALTER TABLE exports.export_artifacts ENABLE ROW LEVEL SECURITY;
ALTER TABLE exports.export_artifacts FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON exports.export_artifacts USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE audit.audit_events ADD CONSTRAINT fk_audit_audit_events_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE UNIQUE INDEX uq_audit_audit_events_source_event ON audit.audit_events (workspace_id,source_event_id);
CREATE INDEX ix_audit_audit_events_1 ON audit.audit_events (workspace_id,occurred_at DESC,id DESC);
CREATE INDEX ix_audit_audit_events_2 ON audit.audit_events (workspace_id,resource_id,occurred_at DESC,id DESC);
-- U01: SELECT and a 12-column INSERT (no created_at) for docrelay_app only; guard triggers audit_events_no_update_delete and
-- audit_events_no_truncate (ENABLE ALWAYS, restrict_violation) as defence in depth (migration 20261221134312_AuditEvents).
ALTER TABLE audit.audit_events ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.audit_events FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON audit.audit_events USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
CREATE INDEX ix_audit_admin_events_1 ON audit.admin_events (created_at DESC,id DESC);
ALTER TABLE reporting.collection_projections ADD CONSTRAINT fk_reporting_collection_projections_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_reporting_collection_projections_1 ON reporting.collection_projections (workspace_id,status,due_at);
CREATE INDEX ix_reporting_collection_projections_2 ON reporting.collection_projections (workspace_id,assignee_id,updated_at DESC,id DESC);
ALTER TABLE reporting.collection_projections ENABLE ROW LEVEL SECURITY;
ALTER TABLE reporting.collection_projections FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON reporting.collection_projections USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE reporting.daily_metrics ADD CONSTRAINT fk_reporting_daily_metrics_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE reporting.daily_metrics ENABLE ROW LEVEL SECURITY;
ALTER TABLE reporting.daily_metrics FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON reporting.daily_metrics USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE messaging.outbox_messages ADD CONSTRAINT fk_messaging_outbox_messages_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_messaging_outbox_messages_1 ON messaging.outbox_messages (workspace_id,status,available_at,id);
ALTER TABLE messaging.outbox_messages ENABLE ROW LEVEL SECURITY;
ALTER TABLE messaging.outbox_messages FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON messaging.outbox_messages USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE messaging.inbox_messages ADD CONSTRAINT fk_messaging_inbox_messages_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
ALTER TABLE messaging.inbox_messages ENABLE ROW LEVEL SECURITY;
ALTER TABLE messaging.inbox_messages FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON messaging.inbox_messages USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE messaging.jobs ADD CONSTRAINT fk_messaging_jobs_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_messaging_jobs_1 ON messaging.jobs (workspace_id,status,created_at);
ALTER TABLE messaging.jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE messaging.jobs FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON messaging.jobs USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
ALTER TABLE messaging.dispatch_queue ADD CONSTRAINT fk_messaging_dispatch_queue_job_id FOREIGN KEY (workspace_hint_id,job_id) REFERENCES messaging.jobs(workspace_id,id) ON DELETE RESTRICT;
CREATE INDEX ix_messaging_dispatch_queue_1 ON messaging.dispatch_queue (lane,available_at,id) WHERE status='queued';
CREATE INDEX ix_messaging_dispatch_queue_2 ON messaging.dispatch_queue (lease_until,id) WHERE status='running';
ALTER TABLE messaging.idempotency_requests ADD CONSTRAINT fk_messaging_idempotency_requests_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT;
CREATE INDEX ix_messaging_idempotency_requests_1 ON messaging.idempotency_requests (workspace_id,expires_at);
ALTER TABLE messaging.idempotency_requests ENABLE ROW LEVEL SECURITY;
ALTER TABLE messaging.idempotency_requests FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON messaging.idempotency_requests USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid) WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
COMMIT;
