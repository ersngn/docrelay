-- Run AFTER schema.reference.sql, in disposable DB as privileged test bootstrap account.
-- Not executed in authoring environment. Never use production data or this role in prod.
BEGIN;
CREATE ROLE docrelay_rls_smoke NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA workspace, contacts TO docrelay_rls_smoke;
GRANT SELECT, INSERT ON workspace.workspaces, contacts.contacts TO docrelay_rls_smoke;
SET LOCAL ROLE docrelay_rls_smoke;
SELECT set_config('app.workspace_id','00000000-0000-4000-8000-000000000001',true);
INSERT INTO workspace.workspaces(id,name,slug,locale,time_zone,billing_country,currency,region_code)
VALUES ('00000000-0000-4000-8000-000000000001','A','a-smoke','tr','Europe/Istanbul','TR','TRY','test');
INSERT INTO contacts.contacts(id,workspace_id,type,display_name,email,email_normalized,locale)
VALUES ('00000000-0000-4000-8000-000000000011','00000000-0000-4000-8000-000000000001','person','Sample A','a@example.invalid','a@example.invalid','tr');
SELECT set_config('app.workspace_id','00000000-0000-4000-8000-000000000002',true);
INSERT INTO workspace.workspaces(id,name,slug,locale,time_zone,billing_country,currency,region_code)
VALUES ('00000000-0000-4000-8000-000000000002','B','b-smoke','en','UTC','US','USD','test');
DO $$ BEGIN
  IF EXISTS (SELECT 1 FROM contacts.contacts WHERE id='00000000-0000-4000-8000-000000000011') THEN RAISE EXCEPTION 'Tenant leak'; END IF;
  BEGIN
    INSERT INTO contacts.contacts(id,workspace_id,type,display_name,email,email_normalized,locale)
    VALUES ('00000000-0000-4000-8000-000000000012','00000000-0000-4000-8000-000000000001','person','Bad','bad@example.invalid','bad@example.invalid','en');
    RAISE EXCEPTION 'Cross-tenant INSERT unexpectedly succeeded';
  EXCEPTION WHEN insufficient_privilege THEN NULL; END;
END $$;
SELECT set_config('app.workspace_id','',true);
DO $$ BEGIN IF EXISTS(SELECT 1 FROM contacts.contacts) THEN RAISE EXCEPTION 'Missing scope leak'; END IF; END $$;
RESET ROLE;
ROLLBACK;
