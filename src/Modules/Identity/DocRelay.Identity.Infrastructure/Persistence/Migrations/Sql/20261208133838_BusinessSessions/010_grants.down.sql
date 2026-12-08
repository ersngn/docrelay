-- Reverts the I02 credential read grant (the sessions table and its grants go with the table drop).
REVOKE SELECT ("password_hash", "two_factor_enabled") ON TABLE "identity"."users" FROM "docrelay_control";
