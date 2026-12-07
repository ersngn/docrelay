CREATE SCHEMA IF NOT EXISTS "automation";
REVOKE ALL ON SCHEMA "automation" FROM PUBLIC;
GRANT USAGE ON SCHEMA "automation" TO "docrelay_app";