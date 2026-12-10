GRANT USAGE ON SCHEMA "workspace" TO "docrelay_control";
GRANT INSERT ("id", "name", "slug", "status", "locale", "time_zone", "billing_country", "currency", "region_code") ON TABLE "workspace"."workspaces" TO "docrelay_app";
GRANT SELECT ("id", "name", "slug", "status", "locale") ON TABLE "workspace"."workspaces" TO "docrelay_control";
GRANT SELECT, INSERT, UPDATE ("role", "status", "can_download", "version", "updated_at") ON TABLE "workspace"."memberships" TO "docrelay_app";
GRANT SELECT ("workspace_id", "user_id", "role", "status") ON TABLE "workspace"."memberships" TO "docrelay_control";
GRANT SELECT, INSERT ON TABLE "workspace"."settings" TO "docrelay_app";
GRANT SELECT ON TABLE "workspace"."creation_requests" TO "docrelay_control";
GRANT INSERT ("id", "user_id", "idempotency_key", "request_hash", "created_workspace_id", "status", "lease_token", "lease_until", "expires_at") ON TABLE "workspace"."creation_requests" TO "docrelay_control";
GRANT UPDATE ("status", "status_code", "lease_token", "lease_until", "completed_at") ON TABLE "workspace"."creation_requests" TO "docrelay_control";
