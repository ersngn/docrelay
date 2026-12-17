GRANT SELECT, INSERT, UPDATE ("name", "version", "updated_at") ON TABLE "templates"."templates" TO "docrelay_app";
GRANT SELECT, INSERT, UPDATE ("version", "description") ON TABLE "templates"."template_versions" TO "docrelay_app";
GRANT SELECT, INSERT, DELETE ON TABLE "templates"."template_fields" TO "docrelay_app";
