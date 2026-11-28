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

DO $bootstrap$
DECLARE
  migrator_password text := current_setting('docrelay.migrator_password', true);
  app_password      text := current_setting('docrelay.app_password', true);
  membership        record;
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'docrelay_migrator') THEN
    CREATE ROLE docrelay_migrator LOGIN;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'docrelay_app') THEN
    CREATE ROLE docrelay_app LOGIN;
  END IF;

  -- Re-assert attributes every run so drift is corrected.
  ALTER ROLE docrelay_migrator LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS INHERIT;
  ALTER ROLE docrelay_app      LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT;

  -- Passwords: re-raise without the statement text so a failure cannot echo the secret into logs.
  BEGIN
    IF coalesce(migrator_password, '') <> '' THEN
      EXECUTE format('ALTER ROLE docrelay_migrator PASSWORD %L', migrator_password);
    END IF;
    IF coalesce(app_password, '') <> '' THEN
      EXECUTE format('ALTER ROLE docrelay_app PASSWORD %L', app_password);
    END IF;
  EXCEPTION WHEN OTHERS THEN
    RAISE EXCEPTION 'Setting a DocRelay role password failed (SQLSTATE %); statement text suppressed.', SQLSTATE;
  END;

  -- No session defaults for the runtime role (a default app.workspace_id would survive pool resets).
  ALTER ROLE docrelay_app RESET ALL;
  EXECUTE format('ALTER ROLE docrelay_app IN DATABASE %I RESET ALL', current_database());

  -- The runtime role must not inherit or SET ROLE into any other role (e.g. the owner). Revoke each
  -- membership as recorded by its grantor (PostgreSQL 16+ tracks grantors separately).
  FOR membership IN
    SELECT g.rolname AS granted_role, gr.rolname AS grantor
    FROM pg_catalog.pg_auth_members m
    JOIN pg_catalog.pg_roles g  ON g.oid  = m.roleid
    JOIN pg_catalog.pg_roles u  ON u.oid  = m.member
    JOIN pg_catalog.pg_roles gr ON gr.oid = m.grantor
    WHERE u.rolname = 'docrelay_app'
  LOOP
    EXECUTE format('REVOKE %I FROM docrelay_app GRANTED BY %I CASCADE', membership.granted_role, membership.grantor);
  END LOOP;

  -- Database-level privileges: nothing for PUBLIC (this also removes TEMP); remove any direct grants to
  -- the runtime role, then grant exactly CONNECT. The migrator may create schemas.
  EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database());
  EXECUTE format('REVOKE ALL ON DATABASE %I FROM docrelay_app', current_database());
  EXECUTE format('GRANT CONNECT, CREATE ON DATABASE %I TO docrelay_migrator', current_database());
  EXECUTE format('GRANT CONNECT ON DATABASE %I TO docrelay_app', current_database());

  -- The public schema is not used by DocRelay.
  REVOKE ALL ON SCHEMA public FROM PUBLIC;
  REVOKE ALL ON SCHEMA public FROM docrelay_app;

  -- Functions created by migrations are not executable by everyone by default.
  ALTER DEFAULT PRIVILEGES FOR ROLE docrelay_migrator REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

  -- ---- Final assertions: fail closed on anything this script could not (or must not) fix itself ----
  -- Safe repairs are done above. Everything below is either verification of those repairs or drift
  -- whose repair could destroy or re-home data (ownership, default ACLs) and needs a human decision.
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles r WHERE r.rolname = 'docrelay_app'
             AND (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication OR r.rolinherit)) THEN
    RAISE EXCEPTION 'docrelay_app attributes could not be restored (SUPERUSER/BYPASSRLS/CREATEROLE/CREATEDB/REPLICATION/INHERIT).';
  END IF;
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspowner = 'docrelay_app'::regrole)
     OR EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.relowner = 'docrelay_app'::regrole) THEN
    RAISE EXCEPTION 'docrelay_app owns schemas or relations; reassign them to docrelay_migrator deliberately (not done automatically).';
  END IF;
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members m JOIN pg_catalog.pg_roles u ON u.oid = m.member
             WHERE u.rolname = 'docrelay_app') THEN
    RAISE EXCEPTION 'docrelay_app still has role memberships; revoke them before continuing.';
  END IF;
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_default_acl d, LATERAL aclexplode(d.defaclacl) a
             WHERE a.grantee = 'docrelay_app'::regrole) THEN
    RAISE EXCEPTION 'Default privileges grant to docrelay_app; remove them (runtime grants must be explicit per table).';
  END IF;
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_db_role_setting s WHERE s.setrole = 'docrelay_app'::regrole) THEN
    RAISE EXCEPTION 'docrelay_app has role-level settings; they must be empty.';
  END IF;
  IF has_database_privilege('docrelay_app', current_database(), 'CREATE')
     OR has_database_privilege('docrelay_app', current_database(), 'TEMP') THEN
    RAISE EXCEPTION 'docrelay_app must have only CONNECT on the database.';
  END IF;
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname = current_database()
             AND d.datdba IN ('docrelay_app'::regrole, 'docrelay_migrator'::regrole)) THEN
    RAISE EXCEPTION 'The database must not be owned by a DocRelay application role.';
  END IF;
END
$bootstrap$;

RESET docrelay.migrator_password;
RESET docrelay.app_password;
