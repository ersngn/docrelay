namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>identity</c> schema (ADR-015 §3/§9 and Amendments A1–A4), owned by the tests and
/// independent of the code under test: it is not built from the migration's SQL scripts or any production helper. It was
/// captured once from PostgreSQL 17 after migrating the reviewed I01-T01 head <c>c708891</c> (before the A4 refactoring)
/// and reviewed line by line against ADR-015. A deliberate schema or privilege change edits this file in the same
/// reviewed PR as the new migration; an accidental change to a migration script or helper fails the invariant tests.
/// </summary>
internal static class IdentityCatalogExpectation
{
    public const string Schema = "identity";

    public const string Users = "users";

    public const string UserTokens = "user_tokens";

    public const string OutboundMessages = "outbound_messages";

    /// <summary>ADR-015 Amendment A5: append-only consent evidence; a global Identity table without RLS.</summary>
    public const string ConsentRecords = "consent_records";

    /// <summary>ADR-015 Amendment A6: shared per-client quota windows (keyed hashes only); a global Identity table without RLS.</summary>
    public const string RequestQuotas = "request_quotas";

    /// <summary>I02 (ADR-015 A8.1): durable business sessions.</summary>
    public const string Sessions = "sessions";

    /// <summary>I04 (ADR-015 A11): the MFA, budget and step-up tables.</summary>
    public const string MfaAuthenticators = "mfa_authenticators";

    public const string MfaSetups = "mfa_setups";

    public const string MfaRecoveryCodes = "mfa_recovery_codes";

    public const string MfaChallenges = "mfa_challenges";

    public const string MfaFailureBudgets = "mfa_failure_budgets";

    public const string StepUpGrants = "step_up_grants";

    /// <summary>
    /// I04 monotonic guards (ADR-015 A11, design §5.2): every non-internal trigger of the schema, ENABLE ALWAYS ('A'), with
    /// its exact definition (the users activation guard is pinned separately above).
    /// </summary>
    public static IReadOnlySet<string> MfaGuardTriggers { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "mfa_authenticators|mfa_authenticators_guard|A|CREATE TRIGGER mfa_authenticators_guard BEFORE UPDATE ON identity.mfa_authenticators FOR EACH ROW EXECUTE FUNCTION identity.mfa_authenticators_guard()",
        "mfa_challenges|mfa_challenges_guard|A|CREATE TRIGGER mfa_challenges_guard BEFORE UPDATE ON identity.mfa_challenges FOR EACH ROW EXECUTE FUNCTION identity.mfa_terminal_guard('consumed_at')",
        "mfa_failure_budgets|mfa_failure_budgets_guard|A|CREATE TRIGGER mfa_failure_budgets_guard BEFORE UPDATE ON identity.mfa_failure_budgets FOR EACH ROW EXECUTE FUNCTION identity.mfa_failure_budgets_guard()",
        "mfa_recovery_codes|mfa_recovery_codes_guard|A|CREATE TRIGGER mfa_recovery_codes_guard BEFORE UPDATE ON identity.mfa_recovery_codes FOR EACH ROW EXECUTE FUNCTION identity.mfa_terminal_guard('used_at', 'revoked_at')",
        "mfa_setups|mfa_setups_guard|A|CREATE TRIGGER mfa_setups_guard BEFORE UPDATE ON identity.mfa_setups FOR EACH ROW EXECUTE FUNCTION identity.mfa_terminal_guard('consumed_at', 'superseded_at')",
        "step_up_grants|step_up_grants_guard|A|CREATE TRIGGER step_up_grants_guard BEFORE UPDATE ON identity.step_up_grants FOR EACH ROW EXECUTE FUNCTION identity.mfa_terminal_guard('consumed_at', 'superseded_at')",
    };

    /// <summary>The I04 guard functions: plain (not SECURITY DEFINER), search_path pg_catalog, no EXECUTE for application roles.</summary>
    public static IReadOnlySet<string> MfaGuardFunctions { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "mfa_authenticators_guard|secdef=false|search_path=pg_catalog",
        "mfa_failure_budgets_guard|secdef=false|search_path=pg_catalog",
        "mfa_terminal_guard|secdef=false|search_path=pg_catalog",
    };

    /// <summary>Every column: <c>table|position|name|type|not null|default</c> (PostgreSQL deparse).</summary>
    public static IReadOnlySet<string> Columns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "consent_records|1|id|uuid|t|",
        "consent_records|2|user_id|uuid|t|",
        "consent_records|3|document|character varying(48)|t|",
        "consent_records|4|version|character varying(40)|t|",
        "consent_records|5|decision|character varying(48)|t|",
        "consent_records|6|locale|character varying(10)|t|",
        "consent_records|7|recorded_at|timestamp with time zone|t|clock_timestamp()",
        "outbound_messages|1|id|uuid|t|",
        "outbound_messages|2|user_id|uuid|t|",
        "outbound_messages|3|kind|character varying(48)|t|",
        "outbound_messages|4|recipient_email|character varying(256)|t|",
        "outbound_messages|5|locale|character varying(10)|t|",
        "outbound_messages|6|payload|bytea|t|",
        "outbound_messages|7|key_version|integer|t|",
        "outbound_messages|8|status|character varying(48)|t|'queued'::character varying",
        "outbound_messages|9|attempt_count|integer|t|0",
        "outbound_messages|10|max_attempts|integer|t|",
        "outbound_messages|11|available_at|timestamp with time zone|t|now()",
        "outbound_messages|12|lease_until|timestamp with time zone|f|",
        "outbound_messages|13|lease_token|uuid|f|",
        "outbound_messages|14|last_error_code|character varying(64)|f|",
        "outbound_messages|15|sent_at|timestamp with time zone|f|",
        "outbound_messages|16|expires_at|timestamp with time zone|t|",
        "outbound_messages|17|created_at|timestamp with time zone|t|now()",
        "request_quotas|1|operation|character varying(32)|t|",
        "request_quotas|2|partition_hash|bytea|t|",
        "request_quotas|3|window_ends_at|timestamp with time zone|t|",
        "request_quotas|4|permits_used|integer|t|",
        "sessions|1|id|uuid|t|",
        "sessions|2|user_id|uuid|t|",
        "sessions|3|audience|character varying(16)|t|",
        "sessions|4|secret_hash|bytea|t|",
        "sessions|5|security_stamp_hash|bytea|t|",
        "sessions|6|persistent|boolean|t|",
        "sessions|7|created_at|timestamp with time zone|t|clock_timestamp()",
        "sessions|8|last_seen_at|timestamp with time zone|t|",
        "sessions|9|expires_at|timestamp with time zone|t|",
        "sessions|10|revoked_at|timestamp with time zone|f|",
        // I04 (ADR-015 A11): MFA authenticators, setups, recovery codes, challenges, failure budgets, step-up grants.
        "mfa_authenticators|1|user_id|uuid|t|",
        "mfa_authenticators|2|protected_secret|bytea|t|",
        "mfa_authenticators|3|last_used_step|bigint|t|",
        "mfa_authenticators|4|enabled_at|timestamp with time zone|t|",
        "mfa_authenticators|5|disabled_at|timestamp with time zone|f|",
        "mfa_challenges|1|id|uuid|t|",
        "mfa_challenges|2|user_id|uuid|t|",
        "mfa_challenges|3|binding_hash|bytea|t|",
        "mfa_challenges|4|stamp_hash|bytea|t|",
        "mfa_challenges|5|remember_me|boolean|t|",
        "mfa_challenges|6|replaced_session_id|uuid|f|",
        "mfa_challenges|7|created_at|timestamp with time zone|t|clock_timestamp()",
        "mfa_challenges|8|expires_at|timestamp with time zone|t|",
        "mfa_challenges|9|failed_attempts|integer|t|",
        "mfa_challenges|10|consumed_at|timestamp with time zone|f|",
        "mfa_failure_budgets|1|user_id|uuid|t|",
        "mfa_failure_budgets|2|factor|character varying(16)|t|",
        "mfa_failure_budgets|3|window_started_at|timestamp with time zone|t|",
        "mfa_failure_budgets|4|failures|integer|t|",
        "mfa_failure_budgets|5|cooldown_until|timestamp with time zone|f|",
        "mfa_recovery_codes|1|id|uuid|t|",
        "mfa_recovery_codes|2|user_id|uuid|t|",
        "mfa_recovery_codes|3|code_hash|character varying(256)|t|",
        "mfa_recovery_codes|4|created_at|timestamp with time zone|t|clock_timestamp()",
        "mfa_recovery_codes|5|used_at|timestamp with time zone|f|",
        "mfa_recovery_codes|6|revoked_at|timestamp with time zone|f|",
        "mfa_setups|1|id|uuid|t|",
        "mfa_setups|2|user_id|uuid|t|",
        "mfa_setups|3|session_id|uuid|t|",
        "mfa_setups|4|protected_secret|bytea|t|",
        "mfa_setups|5|created_at|timestamp with time zone|t|clock_timestamp()",
        "mfa_setups|6|expires_at|timestamp with time zone|t|",
        "mfa_setups|7|consumed_at|timestamp with time zone|f|",
        "mfa_setups|8|superseded_at|timestamp with time zone|f|",
        "step_up_grants|1|id|uuid|t|",
        "step_up_grants|2|session_id|uuid|t|",
        "step_up_grants|3|user_id|uuid|t|",
        "step_up_grants|4|action|character varying(64)|t|",
        "step_up_grants|5|resource_id|uuid|f|",
        "step_up_grants|6|created_at|timestamp with time zone|t|clock_timestamp()",
        "step_up_grants|7|expires_at|timestamp with time zone|t|",
        "step_up_grants|8|consumed_at|timestamp with time zone|f|",
        "step_up_grants|9|superseded_at|timestamp with time zone|f|",
        "user_tokens|1|user_id|uuid|t|",
        "user_tokens|2|login_provider|character varying(128)|t|",
        "user_tokens|3|name|character varying(128)|t|",
        "user_tokens|4|value|text|f|",
        "users|1|id|uuid|t|",
        "users|2|display_name|character varying(160)|f|",
        "users|3|locale|character varying(10)|t|",
        "users|4|time_zone|character varying(80)|t|",
        "users|5|created_at|timestamp with time zone|t|now()",
        "users|6|user_name|character varying(256)|t|",
        "users|7|normalized_user_name|character varying(256)|t|",
        "users|8|email|character varying(256)|t|",
        "users|9|normalized_email|character varying(256)|t|",
        "users|10|email_confirmed|boolean|t|false",
        "users|11|password_hash|text|f|",
        "users|12|security_stamp|text|f|",
        "users|13|concurrency_stamp|text|f|",
        "users|14|phone_number|text|f|",
        "users|15|phone_number_confirmed|boolean|t|",
        "users|16|two_factor_enabled|boolean|t|",
        "users|17|lockout_end|timestamp with time zone|f|",
        "users|18|lockout_enabled|boolean|t|",
        "users|19|access_failed_count|integer|t|",
    };

    /// <summary>Every constraint: <c>table|name|definition</c>.</summary>
    public static IReadOnlySet<string> Constraints { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "consent_records|ck_consent_records_decision|CHECK (((((document)::text = 'terms'::text) AND ((decision)::text = 'accepted'::text)) OR (((document)::text = 'marketing'::text) AND ((decision)::text = ANY ((ARRAY['granted'::character varying, 'withdrawn'::character varying])::text[])))))",
        "consent_records|ck_consent_records_document|CHECK (((document)::text = ANY ((ARRAY['terms'::character varying, 'marketing'::character varying])::text[])))",
        "consent_records|ck_consent_records_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "consent_records|ck_consent_records_locale|CHECK (((locale)::text = ANY ((ARRAY['tr'::character varying, 'en'::character varying])::text[])))",
        "consent_records|ck_consent_records_version|CHECK (((version)::text ~ '^[A-Za-z0-9._-]{1,40}$'::text))",
        "consent_records|fk_consent_records_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "consent_records|pk_consent_records|PRIMARY KEY (id)",
        "outbound_messages|ck_outbound_messages_attempts|CHECK (((attempt_count >= 0) AND (max_attempts > 0) AND (attempt_count <= max_attempts)))",
        "outbound_messages|ck_outbound_messages_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "outbound_messages|ck_outbound_messages_kind|CHECK (((kind)::text = ANY ((ARRAY['email_verification'::character varying, 'password_reset'::character varying, 'email_change'::character varying])::text[])))",
        "outbound_messages|ck_outbound_messages_queued_attempt_left|CHECK ((((status)::text <> 'queued'::text) OR (attempt_count < max_attempts)))",
        "outbound_messages|ck_outbound_messages_sending_lease|CHECK ((((status)::text <> 'sending'::text) OR ((lease_token IS NOT NULL) AND (lease_until IS NOT NULL))))",
        "outbound_messages|ck_outbound_messages_status|CHECK (((status)::text = ANY ((ARRAY['queued'::character varying, 'sending'::character varying, 'sent'::character varying, 'dead'::character varying])::text[])))",
        "outbound_messages|fk_outbound_messages_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "outbound_messages|pk_outbound_messages|PRIMARY KEY (id)",
        "request_quotas|ck_request_quotas_operation|CHECK (((operation)::text = ANY ((ARRAY['register'::character varying, 'verify_email'::character varying, 'resend_verification'::character varying, 'sign_in'::character varying, 'sign_in_account'::character varying, 'sign_in_account_client'::character varying, 'mfa_verify'::character varying, 'step_up_session'::character varying, 'mfa_confirm_session'::character varying])::text[])))",
        "request_quotas|ck_request_quotas_partition_hash|CHECK ((octet_length(partition_hash) = 32))",
        "request_quotas|ck_request_quotas_permits_used|CHECK (((permits_used >= 1) AND (permits_used <= 1000001)))",
        "request_quotas|pk_request_quotas|PRIMARY KEY (operation, partition_hash)",
        "sessions|ck_sessions_audience|CHECK (((audience)::text = 'business'::text))",
        "sessions|ck_sessions_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "sessions|ck_sessions_secret_hash|CHECK ((octet_length(secret_hash) = 32))",
        "sessions|ck_sessions_security_stamp_hash|CHECK ((octet_length(security_stamp_hash) = 32))",
        "sessions|ck_sessions_times|CHECK (((last_seen_at <= expires_at) AND (created_at < expires_at)))",
        "sessions|fk_sessions_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "sessions|pk_sessions|PRIMARY KEY (id)",
        "mfa_authenticators|ck_mfa_authenticators_last_used_step|CHECK ((last_used_step >= 0))",
        "mfa_authenticators|fk_mfa_authenticators_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "mfa_authenticators|pk_mfa_authenticators|PRIMARY KEY (user_id)",
        "mfa_challenges|ck_mfa_challenges_binding_hash|CHECK ((octet_length(binding_hash) = 32))",
        "mfa_challenges|ck_mfa_challenges_failed_attempts|CHECK (((failed_attempts >= 0) AND (failed_attempts <= 5)))",
        "mfa_challenges|ck_mfa_challenges_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "mfa_challenges|ck_mfa_challenges_stamp_hash|CHECK ((octet_length(stamp_hash) = 32))",
        "mfa_challenges|ck_mfa_challenges_times|CHECK ((created_at < expires_at))",
        "mfa_challenges|fk_mfa_challenges_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "mfa_challenges|pk_mfa_challenges|PRIMARY KEY (id)",
        "mfa_failure_budgets|ck_mfa_failure_budgets_factor|CHECK (((factor)::text = ANY ((ARRAY['totp'::character varying, 'recovery'::character varying])::text[])))",
        "mfa_failure_budgets|ck_mfa_failure_budgets_failures|CHECK (((failures >= 1) AND (failures <= 20)))",
        "mfa_failure_budgets|fk_mfa_failure_budgets_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "mfa_failure_budgets|pk_mfa_failure_budgets|PRIMARY KEY (user_id, factor)",
        "mfa_recovery_codes|ck_mfa_recovery_codes_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "mfa_recovery_codes|ck_mfa_recovery_codes_terminal|CHECK (((used_at IS NULL) OR (revoked_at IS NULL)))",
        "mfa_recovery_codes|fk_mfa_recovery_codes_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "mfa_recovery_codes|pk_mfa_recovery_codes|PRIMARY KEY (id)",
        "mfa_setups|ck_mfa_setups_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "mfa_setups|ck_mfa_setups_times|CHECK ((created_at < expires_at))",
        "mfa_setups|fk_mfa_setups_sessions|FOREIGN KEY (session_id) REFERENCES identity.sessions(id) ON DELETE RESTRICT",
        "mfa_setups|fk_mfa_setups_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "mfa_setups|pk_mfa_setups|PRIMARY KEY (id)",
        "step_up_grants|ck_step_up_grants_action|CHECK (((action)::text = ANY ((ARRAY['mfa.setup'::character varying, 'mfa.disable'::character varying])::text[])))",
        "step_up_grants|ck_step_up_grants_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "step_up_grants|ck_step_up_grants_resource|CHECK ((((action)::text <> ALL ((ARRAY['mfa.setup'::character varying, 'mfa.disable'::character varying])::text[])) OR (resource_id IS NULL)))",
        "step_up_grants|ck_step_up_grants_terminal|CHECK (((consumed_at IS NULL) OR (superseded_at IS NULL)))",
        "step_up_grants|ck_step_up_grants_times|CHECK ((created_at < expires_at))",
        "step_up_grants|fk_step_up_grants_sessions|FOREIGN KEY (session_id) REFERENCES identity.sessions(id) ON DELETE RESTRICT",
        "step_up_grants|fk_step_up_grants_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "step_up_grants|pk_step_up_grants|PRIMARY KEY (id)",
        "user_tokens|fk_user_tokens_users|FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE RESTRICT",
        "user_tokens|pk_user_tokens|PRIMARY KEY (user_id, login_provider, name)",
        "users|ck_users_activation_state|CHECK (((email_confirmed AND (password_hash IS NOT NULL) AND (password_hash <> ''::text) AND (display_name IS NOT NULL) AND (btrim((display_name)::text) <> ''::text)) OR ((NOT email_confirmed) AND (password_hash IS NULL) AND (display_name IS NULL))))",
        "users|pk_users|PRIMARY KEY (id)",
    };

    /// <summary>Every index: <c>table|name|definition</c> (partial-index predicates included).</summary>
    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "consent_records|pk_consent_records|CREATE UNIQUE INDEX pk_consent_records ON identity.consent_records USING btree (id)",
        "outbound_messages|ix_outbound_messages_queued|CREATE INDEX ix_outbound_messages_queued ON identity.outbound_messages USING btree (available_at, id) WHERE ((status)::text = 'queued'::text)",
        "outbound_messages|ix_outbound_messages_sending|CREATE INDEX ix_outbound_messages_sending ON identity.outbound_messages USING btree (lease_until, id) WHERE ((status)::text = 'sending'::text)",
        "outbound_messages|pk_outbound_messages|CREATE UNIQUE INDEX pk_outbound_messages ON identity.outbound_messages USING btree (id)",
        "request_quotas|ix_request_quotas_window_ends_at|CREATE INDEX ix_request_quotas_window_ends_at ON identity.request_quotas USING btree (window_ends_at)",
        "request_quotas|pk_request_quotas|CREATE UNIQUE INDEX pk_request_quotas ON identity.request_quotas USING btree (operation, partition_hash)",
        "sessions|ix_sessions_user_id_expires_at|CREATE INDEX ix_sessions_user_id_expires_at ON identity.sessions USING btree (user_id, expires_at)",
        "sessions|pk_sessions|CREATE UNIQUE INDEX pk_sessions ON identity.sessions USING btree (id)",
        "sessions|ux_sessions_secret_hash|CREATE UNIQUE INDEX ux_sessions_secret_hash ON identity.sessions USING btree (secret_hash)",
        "mfa_authenticators|pk_mfa_authenticators|CREATE UNIQUE INDEX pk_mfa_authenticators ON identity.mfa_authenticators USING btree (user_id)",
        "mfa_challenges|pk_mfa_challenges|CREATE UNIQUE INDEX pk_mfa_challenges ON identity.mfa_challenges USING btree (id)",
        "mfa_failure_budgets|pk_mfa_failure_budgets|CREATE UNIQUE INDEX pk_mfa_failure_budgets ON identity.mfa_failure_budgets USING btree (user_id, factor)",
        "mfa_recovery_codes|ix_mfa_recovery_codes_live_user|CREATE INDEX ix_mfa_recovery_codes_live_user ON identity.mfa_recovery_codes USING btree (user_id) WHERE ((used_at IS NULL) AND (revoked_at IS NULL))",
        "mfa_recovery_codes|pk_mfa_recovery_codes|CREATE UNIQUE INDEX pk_mfa_recovery_codes ON identity.mfa_recovery_codes USING btree (id)",
        "mfa_setups|pk_mfa_setups|CREATE UNIQUE INDEX pk_mfa_setups ON identity.mfa_setups USING btree (id)",
        "mfa_setups|ux_mfa_setups_live_session|CREATE UNIQUE INDEX ux_mfa_setups_live_session ON identity.mfa_setups USING btree (session_id) WHERE ((consumed_at IS NULL) AND (superseded_at IS NULL))",
        "step_up_grants|pk_step_up_grants|CREATE UNIQUE INDEX pk_step_up_grants ON identity.step_up_grants USING btree (id)",
        "step_up_grants|ux_step_up_grants_live_resource|CREATE UNIQUE INDEX ux_step_up_grants_live_resource ON identity.step_up_grants USING btree (session_id, action, resource_id) WHERE ((resource_id IS NOT NULL) AND (consumed_at IS NULL) AND (superseded_at IS NULL))",
        "step_up_grants|ux_step_up_grants_live|CREATE UNIQUE INDEX ux_step_up_grants_live ON identity.step_up_grants USING btree (session_id, action) WHERE ((resource_id IS NULL) AND (consumed_at IS NULL) AND (superseded_at IS NULL))",
        "user_tokens|pk_user_tokens|CREATE UNIQUE INDEX pk_user_tokens ON identity.user_tokens USING btree (user_id, login_provider, name)",
        "users|pk_users|CREATE UNIQUE INDEX pk_users ON identity.users USING btree (id)",
        "users|ux_users_normalized_email|CREATE UNIQUE INDEX ux_users_normalized_email ON identity.users USING btree (normalized_email)",
        "users|ux_users_normalized_user_name|CREATE UNIQUE INDEX ux_users_normalized_user_name ON identity.users USING btree (normalized_user_name)",
    };

    /// <summary>
    /// The five outbound policies (the fifth since I01-T04, ADR-015 Amendment A7): name, permissive, command (r = SELECT, a = INSERT, w = UPDATE), roles, USING and
    /// WITH CHECK, as PostgreSQL deparses them (single role, single command each; ADR-015 §3).
    /// </summary>
    public static IReadOnlyList<(string Name, bool Permissive, string Command, string Roles, string? Using, string? Check)> OutboundPolicies { get; } =
    [
        ("outbound_mailer_select", true, "r", "docrelay_mailer", "(((status)::text = ANY ((ARRAY['queued'::character varying, 'sending'::character varying])::text[])) AND (expires_at > now()))", null),
        ("outbound_mailer_terminal_select", true, "r", "docrelay_mailer", "(((status)::text = ANY ((ARRAY['sent'::character varying, 'dead'::character varying])::text[])) AND (expires_at > now()))", null), // ADR-015 A7
        ("outbound_mailer_update", true, "w", "docrelay_mailer", "(((status)::text = ANY ((ARRAY['queued'::character varying, 'sending'::character varying])::text[])) AND (expires_at > now()))", "((status)::text = ANY ((ARRAY['queued'::character varying, 'sending'::character varying, 'sent'::character varying, 'dead'::character varying])::text[]))"),
        ("outbound_self_insert", true, "a", "docrelay_control", null, "((user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid) AND ((status)::text = 'queued'::text) AND (attempt_count = 0))"),
        ("outbound_self_select", true, "r", "docrelay_control", "(user_id = (NULLIF(current_setting('app.user_id'::text, true), ''::text))::uuid)", null),
    ];

    /// <summary>ADR-015 Amendment A2: the activation invariant on <c>identity.users</c>.</summary>
    public const string ActivationCheck =
        "CHECK (((email_confirmed AND (password_hash IS NOT NULL) AND (password_hash <> ''::text) AND (display_name IS NOT NULL) AND (btrim((display_name)::text) <> ''::text)) OR ((NOT email_confirmed) AND (password_hash IS NULL) AND (display_name IS NULL))))";

    /// <summary>The single guard trigger (BEFORE UPDATE OF the three columns, ENABLE ALWAYS = 'A').</summary>
    public const string GuardTrigger =
        "CREATE TRIGGER users_activation_guard BEFORE UPDATE OF email_confirmed, password_hash, display_name ON users FOR EACH ROW EXECUTE FUNCTION users_activation_guard()|enabled=A";

    /// <summary>The guard function: exact body, not SECURITY DEFINER, fixed search_path.</summary>
    public const string GuardFunction =
        "\nBEGIN\n  IF OLD.email_confirmed THEN\n    RAISE EXCEPTION 'identity.users: a confirmed account cannot change its confirmation, password or display name'\n      USING ERRCODE = 'check_violation';\n  ELSIF NEW.email_confirmed THEN\n    IF NEW.password_hash IS NULL OR NEW.display_name IS NULL\n       OR NEW.security_stamp IS NOT DISTINCT FROM OLD.security_stamp\n       OR NEW.concurrency_stamp IS NOT DISTINCT FROM OLD.concurrency_stamp THEN\n      RAISE EXCEPTION 'identity.users: activation needs a password, a display name and new stamps'\n        USING ERRCODE = 'check_violation';\n    END IF;\n  ELSIF NEW.password_hash IS NOT NULL OR NEW.display_name IS NOT NULL THEN\n    RAISE EXCEPTION 'identity.users: a pending account receives a password or display name only by activation'\n      USING ERRCODE = 'check_violation';\n  END IF;\n  RETURN NEW;\nEND\n|secdef=false|search_path=pg_catalog";

    public const string EmailConfirmedDefault = "false";

    /// <summary>Exact column privileges of <c>docrelay_control</c> (owner decision D1, ADR-015 §3, Amendment A2).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string[]>> ControlColumnGrants { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string[]>>(StringComparer.Ordinal)
        {
            [Users] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                // I02 (ADR-015 A8.2, owner decision Q3): password_hash and two_factor_enabled for the one credential statement.
                ["SELECT"] = ["id", "user_name", "normalized_user_name", "email", "normalized_email", "email_confirmed", "security_stamp", "concurrency_stamp", "locale",
                    "password_hash", "two_factor_enabled"],
                ["INSERT"] = ["id", "user_name", "normalized_user_name", "email", "normalized_email", "security_stamp",
                    "concurrency_stamp", "phone_number_confirmed", "two_factor_enabled", "lockout_enabled", "access_failed_count", "locale", "time_zone"],
                // I04 (ADR-015 A11): two_factor_enabled, with security_stamp and concurrency_stamp, for the MFA flag update.
                ["UPDATE"] = ["email_confirmed", "password_hash", "display_name", "security_stamp", "concurrency_stamp", "two_factor_enabled"],
            },
            [UserTokens] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["user_id", "login_provider", "name", "value"],
                ["INSERT"] = ["user_id", "login_provider", "name", "value"],
                ["UPDATE"] = ["value"],
            },
            [OutboundMessages] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["INSERT"] = ["id", "user_id", "kind", "recipient_email", "locale", "payload", "key_version", "status", "attempt_count", "max_attempts", "available_at", "expires_at"],
                ["SELECT"] = ["id", "user_id", "kind", "status", "created_at"],
            },
            // Insert only, and never recorded_at (the database clock): no read, change or removal of evidence.
            [ConsentRecords] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["INSERT"] = ["id", "user_id", "document", "version", "decision", "locale"],
            },
            // The atomic upsert (SELECT for the conflict target and RETURNING); plus table-level DELETE for the purge,
            // the one reviewed table-level grant in the schema (CatalogInvariants).
            [RequestQuotas] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["operation", "partition_hash", "window_ends_at", "permits_used"],
                ["INSERT"] = ["operation", "partition_hash", "window_ends_at", "permits_used"],
                ["UPDATE"] = ["window_ends_at", "permits_used"],
            },
            // I02 (ADR-015 A8.1): read every column, insert without created_at and revoked_at, update only the activity and
            // the revocation. No DELETE.
            [Sessions] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["id", "user_id", "audience", "secret_hash", "security_stamp_hash", "persistent", "created_at", "last_seen_at", "expires_at", "revoked_at"],
                ["INSERT"] = ["id", "user_id", "audience", "secret_hash", "security_stamp_hash", "persistent", "last_seen_at", "expires_at"],
                ["UPDATE"] = ["last_seen_at", "revoked_at"],
            },
            // I04 (ADR-015 A11, design §5.2): read every column; insert without the server time and the terminal timestamps;
            // update only the state columns. No DELETE.
            [MfaAuthenticators] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["user_id", "protected_secret", "last_used_step", "enabled_at", "disabled_at"],
                ["INSERT"] = ["user_id", "protected_secret", "last_used_step", "enabled_at"],
                ["UPDATE"] = ["protected_secret", "last_used_step", "enabled_at", "disabled_at"],
            },
            [MfaSetups] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["id", "user_id", "session_id", "protected_secret", "created_at", "expires_at", "consumed_at", "superseded_at"],
                ["INSERT"] = ["id", "user_id", "session_id", "protected_secret", "expires_at"],
                ["UPDATE"] = ["consumed_at", "superseded_at"],
            },
            [MfaRecoveryCodes] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["id", "user_id", "code_hash", "created_at", "used_at", "revoked_at"],
                ["INSERT"] = ["id", "user_id", "code_hash"],
                ["UPDATE"] = ["used_at", "revoked_at"],
            },
            [MfaChallenges] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["id", "user_id", "binding_hash", "stamp_hash", "remember_me", "replaced_session_id", "created_at", "expires_at", "failed_attempts", "consumed_at"],
                ["INSERT"] = ["id", "user_id", "binding_hash", "stamp_hash", "remember_me", "replaced_session_id", "expires_at", "failed_attempts"],
                ["UPDATE"] = ["failed_attempts", "consumed_at"],
            },
            [MfaFailureBudgets] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["user_id", "factor", "window_started_at", "failures", "cooldown_until"],
                ["INSERT"] = ["user_id", "factor", "window_started_at", "failures", "cooldown_until"],
                ["UPDATE"] = ["window_started_at", "failures", "cooldown_until"],
            },
            [StepUpGrants] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["id", "session_id", "user_id", "action", "resource_id", "created_at", "expires_at", "consumed_at", "superseded_at"],
                ["INSERT"] = ["id", "session_id", "user_id", "action", "resource_id", "expires_at"],
                ["UPDATE"] = ["consumed_at", "superseded_at"],
            },
        };

    /// <summary>Exact column privileges of <c>docrelay_mailer</c> (ADR-015 §3; used from I01-T04).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string[]>> MailerColumnGrants { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string[]>>(StringComparer.Ordinal)
        {
            [OutboundMessages] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["id", "kind", "recipient_email", "locale", "payload", "key_version", "status", "attempt_count", "max_attempts", "available_at", "lease_until", "lease_token", "expires_at"],
                ["UPDATE"] = ["status", "attempt_count", "available_at", "lease_until", "lease_token", "last_error_code", "sent_at"],
            },
        };
}
