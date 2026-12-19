-- W02 Down (development only): revoke exactly the column UPDATE privileges granted by the up script.
REVOKE UPDATE ("default_access_policy", "default_reminder_policy_id", "version", "updated_at") ON TABLE "workspace"."settings" FROM "docrelay_app";
REVOKE UPDATE ("name", "locale", "time_zone", "version", "updated_at") ON TABLE "workspace"."workspaces" FROM "docrelay_app";
