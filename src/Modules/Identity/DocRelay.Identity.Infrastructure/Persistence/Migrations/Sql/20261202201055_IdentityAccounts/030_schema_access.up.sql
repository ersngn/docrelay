-- Schema access: USAGE for the control and mailer roles only; the runtime role loses it.
GRANT USAGE ON SCHEMA "identity" TO "docrelay_control", "docrelay_mailer";
REVOKE USAGE ON SCHEMA "identity" FROM "docrelay_app";
