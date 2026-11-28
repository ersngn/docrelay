-- DocRelay database role bootstrap (ADR-013). Idempotent.
--
-- Run ONCE per database by a cluster administrator (local: the compose superuser; production: IaC/DBA),
-- connected to the DocRelay database. Application code and migrations never create roles.
--
-- Optional passwords are passed as session settings so they never live in this file:
--   SET docrelay.migrator_password = '<secret>';  SET docrelay.app_password = '<secret>';
-- If a setting is empty the role's password is left unchanged (e.g. when IAM/certificate auth is used).
-- Do not run with statement logging enabled (log_statement = 'all') when passing passwords.
--
-- Roles:
--   docrelay_migrator  LOGIN; owns module schemas/tables; used only by the DocRelay.Migrator job (DDL).
--   docrelay_app       LOGIN; runtime role for API/Worker. Never owns objects; no DDL; NOBYPASSRLS;
--                      receives explicit per-table DML grants from migrations (no default privileges).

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

  IF coalesce(migrator_password, '') <> '' THEN
    EXECUTE format('ALTER ROLE docrelay_migrator PASSWORD %L', migrator_password);
  END IF;
  IF coalesce(app_password, '') <> '' THEN
    EXECUTE format('ALTER ROLE docrelay_app PASSWORD %L', app_password);
  END IF;

  -- The runtime role must not inherit or SET ROLE into any other role (e.g. the owner).
  FOR membership IN
    SELECT g.rolname AS granted_role
    FROM pg_catalog.pg_auth_members m
    JOIN pg_catalog.pg_roles g ON g.oid = m.roleid
    JOIN pg_catalog.pg_roles u ON u.oid = m.member
    WHERE u.rolname = 'docrelay_app'
  LOOP
    EXECUTE format('REVOKE %I FROM docrelay_app', membership.granted_role);
  END LOOP;

  -- Database-level privileges: nothing for PUBLIC (this also removes TEMP); migrator may create schemas.
  EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database());
  EXECUTE format('GRANT CONNECT, CREATE ON DATABASE %I TO docrelay_migrator', current_database());
  EXECUTE format('GRANT CONNECT ON DATABASE %I TO docrelay_app', current_database());

  -- The public schema is not used by DocRelay.
  REVOKE ALL ON SCHEMA public FROM PUBLIC;
END
$bootstrap$;

RESET docrelay.migrator_password;
RESET docrelay.app_password;
