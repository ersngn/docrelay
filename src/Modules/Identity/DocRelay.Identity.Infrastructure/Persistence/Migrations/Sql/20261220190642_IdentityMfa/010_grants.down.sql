-- Reverses 010_grants.up.sql (the tables are dropped afterwards by the EF down path).
REVOKE UPDATE ("two_factor_enabled") ON TABLE "identity"."users" FROM "docrelay_control";
