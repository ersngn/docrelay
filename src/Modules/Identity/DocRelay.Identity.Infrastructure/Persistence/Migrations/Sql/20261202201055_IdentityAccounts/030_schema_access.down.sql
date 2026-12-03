-- The F02 state of the schema.
REVOKE USAGE ON SCHEMA "identity" FROM "docrelay_control", "docrelay_mailer";
GRANT USAGE ON SCHEMA "identity" TO "docrelay_app";
