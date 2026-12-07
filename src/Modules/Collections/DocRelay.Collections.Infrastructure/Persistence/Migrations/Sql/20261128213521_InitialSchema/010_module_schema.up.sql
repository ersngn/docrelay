CREATE SCHEMA IF NOT EXISTS "collections";
REVOKE ALL ON SCHEMA "collections" FROM PUBLIC;
GRANT USAGE ON SCHEMA "collections" TO "docrelay_app";