-- DocRelay database role bootstrap (ADR-013). Idempotent; corrects drift and fails closed on what it
-- cannot correct.
--
-- Run ONCE per database (and again whenever drift is suspected) by a cluster administrator
-- (local: the compose superuser; production: IaC/DBA), connected to the DocRelay database.
-- Application code and migrations never create roles.
--
-- Optional passwords are passed as session settings so they never live in this file or on a command
-- line (see docs/development/LOCAL_ENVIRONMENT.md: psql \prompt). A pre-hashed SCRAM verifier
-- ('SCRAM-SHA-256$…') is accepted as well. If a setting is empty the password is left unchanged
-- (e.g. when IAM/certificate authentication is used). Do not enable log_statement = 'all' while running.
--
-- Roles:
--   docrelay_migrator  LOGIN; owns module schemas/tables; used only by the DocRelay.Migrator job (DDL).
--   docrelay_app       LOGIN; runtime role for API/Worker. Never owns objects; no DDL; NOBYPASSRLS; no
--                      memberships; no role defaults; only CONNECT plus explicit per-table DML grants.
--   docrelay_scheduler LOGIN; Worker queue-claim role (ADR-016). Same restrictions as docrelay_app; its only
--                      table privileges are column grants on messaging.dispatch_queue (migration-granted).
--   docrelay_control   LOGIN; API control-plane role (ADR-015 §2, I01-T01 amendment). Same restrictions as
--                      docrelay_app; only the migration-granted identity column privileges (and, in W01, the
--                      workspace directory columns).
--   docrelay_mailer    LOGIN; Worker email-relay role (ADR-015 §2). Same restrictions; only the migration-granted
--                      identity.outbound_messages delivery columns. The role exists from I01-T01; its relay,
--                      data source and credentials provisioning belong to I01-T04.

DO $bootstrap$
DECLARE
  migrator_password text := current_setting('docrelay.migrator_password', true);
  app_password      text := current_setting('docrelay.app_password', true);
  scheduler_password text := current_setting('docrelay.scheduler_password', true);
  control_password  text := current_setting('docrelay.control_password', true);
  mailer_password   text := current_setting('docrelay.mailer_password', true);
  membership        record;
  restricted        text;
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'docrelay_migrator') THEN
    CREATE ROLE docrelay_migrator LOGIN;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'docrelay_app') THEN
    CREATE ROLE docrelay_app LOGIN;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'docrelay_scheduler') THEN
    CREATE ROLE docrelay_scheduler LOGIN;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'docrelay_control') THEN
    CREATE ROLE docrelay_control LOGIN;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'docrelay_mailer') THEN
    CREATE ROLE docrelay_mailer LOGIN;
  END IF;

  -- Re-assert attributes every run so drift is corrected.
  ALTER ROLE docrelay_migrator LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS INHERIT;
  ALTER ROLE docrelay_app      LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT;
  ALTER ROLE docrelay_scheduler LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT;
  ALTER ROLE docrelay_control  LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT;
  ALTER ROLE docrelay_mailer   LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT;

  -- Passwords: re-raise without the statement text so a failure cannot echo the secret into logs.
  BEGIN
    IF coalesce(migrator_password, '') <> '' THEN
      EXECUTE format('ALTER ROLE docrelay_migrator PASSWORD %L', migrator_password);
    END IF;
    IF coalesce(app_password, '') <> '' THEN
      EXECUTE format('ALTER ROLE docrelay_app PASSWORD %L', app_password);
    END IF;
    IF coalesce(scheduler_password, '') <> '' THEN
      EXECUTE format('ALTER ROLE docrelay_scheduler PASSWORD %L', scheduler_password);
    END IF;
    IF coalesce(control_password, '') <> '' THEN
      EXECUTE format('ALTER ROLE docrelay_control PASSWORD %L', control_password);
    END IF;
    IF coalesce(mailer_password, '') <> '' THEN
      EXECUTE format('ALTER ROLE docrelay_mailer PASSWORD %L', mailer_password);
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE EXCEPTION 'Setting a DocRelay role password failed (SQLSTATE %); statement text suppressed.', SQLSTATE;
  END;

  -- Restricted (non-owner) roles: docrelay_app, docrelay_scheduler, docrelay_control and docrelay_mailer get
  -- identical repairs.
  FOREACH restricted IN ARRAY ARRAY['docrelay_app', 'docrelay_scheduler', 'docrelay_control', 'docrelay_mailer'] LOOP
    -- No session defaults (a default app.workspace_id would survive pool resets).
    EXECUTE format('ALTER ROLE %I RESET ALL', restricted);
    EXECUTE format('ALTER ROLE %I IN DATABASE %I RESET ALL', restricted, current_database());

    -- No inheriting or SET ROLE into any other role (e.g. the owner). Revoke each membership as recorded by
    -- its grantor (PostgreSQL 16+ tracks grantors separately).
    FOR membership IN
      SELECT g.rolname AS granted_role, gr.rolname AS grantor
      FROM pg_catalog.pg_auth_members m
      JOIN pg_catalog.pg_roles g  ON g.oid  = m.roleid
      JOIN pg_catalog.pg_roles u  ON u.oid  = m.member
      JOIN pg_catalog.pg_roles gr ON gr.oid = m.grantor
      WHERE u.rolname = restricted
    LOOP
      EXECUTE format('REVOKE %I FROM %I GRANTED BY %I CASCADE', membership.granted_role, restricted, membership.grantor);
    END LOOP;

    -- Nor may any other role be a member of a restricted role (it could act as it, e.g. set app.workspace_id
    -- under its grants): revoke in that direction too (ADR-016 §1 "none, in either direction").
    FOR membership IN
      SELECT u.rolname AS member_role, gr.rolname AS grantor
      FROM pg_catalog.pg_auth_members m
      JOIN pg_catalog.pg_roles g  ON g.oid  = m.roleid
      JOIN pg_catalog.pg_roles u  ON u.oid  = m.member
      JOIN pg_catalog.pg_roles gr ON gr.oid = m.grantor
      WHERE g.rolname = restricted
    LOOP
      EXECUTE format('REVOKE %I FROM %I GRANTED BY %I CASCADE', restricted, membership.member_role, membership.grantor);
    END LOOP;

    -- Database: exactly CONNECT.
    EXECUTE format('REVOKE ALL ON DATABASE %I FROM %I', current_database(), restricted);
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I', current_database(), restricted);
    EXECUTE format('REVOKE ALL ON SCHEMA public FROM %I', restricted);
  END LOOP;

  -- Database-level privileges: nothing for PUBLIC (this also removes TEMP). The migrator may create schemas.
  EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database());
  EXECUTE format('GRANT CONNECT, CREATE ON DATABASE %I TO docrelay_migrator', current_database());

  -- The public schema is not used by DocRelay.
  REVOKE ALL ON SCHEMA public FROM PUBLIC;

  -- Functions created by migrations are not executable by everyone by default.
  ALTER DEFAULT PRIVILEGES FOR ROLE docrelay_migrator REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

  -- ---- Final assertions: fail closed on anything this script could not (or must not) fix itself ----
  -- Safe repairs are done above. Everything below is either verification of those repairs or drift
  -- whose repair could destroy or re-home data (ownership, default ACLs) and needs a human decision.
  FOREACH restricted IN ARRAY ARRAY['docrelay_app', 'docrelay_scheduler', 'docrelay_control', 'docrelay_mailer'] LOOP
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles r WHERE r.rolname = restricted
               AND (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication OR r.rolinherit)) THEN
      RAISE EXCEPTION '% attributes could not be restored (SUPERUSER/BYPASSRLS/CREATEROLE/CREATEDB/REPLICATION/INHERIT).', restricted;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspowner = restricted::regrole)
       OR EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.relowner = restricted::regrole) THEN
      RAISE EXCEPTION '% owns schemas or relations; reassign them to docrelay_migrator deliberately (not done automatically).', restricted;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members m
               JOIN pg_catalog.pg_roles u ON u.oid = m.member JOIN pg_catalog.pg_roles g ON g.oid = m.roleid
               WHERE u.rolname = restricted OR g.rolname = restricted) THEN
      RAISE EXCEPTION '% still has role memberships (in either direction); revoke them before continuing.', restricted;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_default_acl d, LATERAL aclexplode(d.defaclacl) a
               WHERE a.grantee = restricted::regrole) THEN
      RAISE EXCEPTION 'Default privileges grant to %; remove them (grants must be explicit per table).', restricted;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_db_role_setting s WHERE s.setrole = restricted::regrole) THEN
      RAISE EXCEPTION '% has role-level settings; they must be empty.', restricted;
    END IF;
    IF has_database_privilege(restricted, current_database(), 'CREATE')
       OR has_database_privilege(restricted, current_database(), 'TEMP') THEN
      RAISE EXCEPTION '% must have only CONNECT on the database.', restricted;
    END IF;
  END LOOP;
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname = current_database()
             AND d.datdba IN ('docrelay_app'::regrole, 'docrelay_migrator'::regrole, 'docrelay_scheduler'::regrole,
                              'docrelay_control'::regrole, 'docrelay_mailer'::regrole)) THEN
    RAISE EXCEPTION 'The database must not be owned by a DocRelay application role.';
  END IF;
END
$bootstrap$;

RESET docrelay.migrator_password;
RESET docrelay.app_password;
RESET docrelay.scheduler_password;
RESET docrelay.control_password;
RESET docrelay.mailer_password;
