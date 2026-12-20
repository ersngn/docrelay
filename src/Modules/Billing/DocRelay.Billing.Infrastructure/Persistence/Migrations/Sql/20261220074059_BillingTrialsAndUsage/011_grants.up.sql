GRANT SELECT ON TABLE "billing"."plans" TO "docrelay_app";
GRANT SELECT ON TABLE "billing"."plan_versions" TO "docrelay_app";
GRANT SELECT ON TABLE "billing"."prices" TO "docrelay_app";
GRANT SELECT, INSERT ("id", "workspace_id", "price_id", "status", "provider", "period_start", "period_end", "trial_end", "cancel_at_period_end", "version", "created_at") ON TABLE "billing"."subscriptions" TO "docrelay_app";
GRANT SELECT, INSERT, UPDATE ("version") ON TABLE "billing"."entitlements" TO "docrelay_app";
GRANT SELECT, INSERT, UPDATE ("committed", "reserved", "version") ON TABLE "billing"."usage_accounts" TO "docrelay_app";
GRANT SELECT, INSERT, UPDATE ("status", "version") ON TABLE "billing"."usage_reservations" TO "docrelay_app";
GRANT SELECT, INSERT ON TABLE "billing"."usage_ledger" TO "docrelay_app";