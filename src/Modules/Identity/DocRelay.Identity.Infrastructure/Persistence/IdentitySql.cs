using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.Identity.Infrastructure.Persistence;

/// <summary>
/// Reviewed SQL for the <c>identity</c> schema security (ADR-015 §3, §8 and the I01-T01 amendment). The migration
/// and the catalog-invariant canonical fixtures use the same text, so the catalog comparison is exact.
/// <list type="bullet">
/// <item><c>identity.users</c> and <c>identity.user_tokens</c> are global accounts: no tenant RLS (owner decision D1),
/// exact column grants to <c>docrelay_control</c> only, never <c>password_hash</c> SELECT, no DELETE.</item>
/// <item><c>identity.outbound_messages</c>: the complete ADR-015 table, constraints, indexes, the four policies and
/// both roles' column grants (owner decision D2: brought forward from I01-T04; the relay stays T04).</item>
/// <item><c>docrelay_app</c> loses USAGE on the schema: the runtime role has no identity access at all.</item>
/// </list>
/// </summary>
public static class IdentitySql
{
    public const string Schema = IdentityModuleDbContext.SchemaName;
    public const string Users = "users";
    public const string UserTokens = "user_tokens";
    public const string OutboundMessages = "outbound_messages";

    /// <summary>ADR-015 §3 <c>uid</c>: the transaction-local, server-established control-plane user.</summary>
    public const string CurrentUserExpression = "NULLIF(current_setting('app.user_id', true), '')::uuid";

    /// <summary>
    /// ADR-015 Amendment A2 (email-first activation): the pending/confirmed account invariant and its single allowed
    /// transition, enforced by the database for every role (including the migrator owner).
    /// <list type="bullet">
    /// <item><c>ck_users_activation_state</c>: a pending account has no password and no display name; a confirmed account
    /// has both.</item>
    /// <item><c>users_activation_guard</c> (BEFORE UPDATE OF the three columns, ENABLE ALWAYS so even replica mode cannot
    /// skip it, plain trigger function, not SECURITY DEFINER): the only change to confirmation, password or display name
    /// is the one initial activation (pending → confirmed with a password, a display name and fresh security and
    /// concurrency stamps). Any UPDATE naming those columns on a confirmed account is rejected, even with unchanged values
    /// (no equality oracle), and a pending account cannot receive a password or name without confirming in the same
    /// statement.</item>
    /// <item>New accounts are pending because <c>docrelay_control</c> cannot insert those three columns (defaults
    /// apply).</item>
    /// </list>
    /// The guard is not proof of mailbox ownership: the token proof stays in the application (residual risk: a
    /// compromised control credential could activate a still-pending account; it cannot touch a confirmed one).
    /// </summary>
    public static string UsersActivationGuard(string schema = Schema)
    {
        var s = TenantSql.Identifier(schema);
        return $$"""
            ALTER TABLE {{s}}."users" ALTER COLUMN "email_confirmed" SET DEFAULT false;
            ALTER TABLE {{s}}."users" ADD CONSTRAINT "ck_users_activation_state" CHECK (
              ("email_confirmed" AND "password_hash" IS NOT NULL AND "password_hash" <> ''
                 AND "display_name" IS NOT NULL AND btrim("display_name") <> '')
              OR (NOT "email_confirmed" AND "password_hash" IS NULL AND "display_name" IS NULL));
            CREATE FUNCTION {{s}}."users_activation_guard"() RETURNS trigger
              LANGUAGE plpgsql SET search_path = pg_catalog AS $guard$
            BEGIN
              IF OLD.email_confirmed THEN
                RAISE EXCEPTION 'identity.users: a confirmed account cannot change its confirmation, password or display name'
                  USING ERRCODE = 'check_violation';
              ELSIF NEW.email_confirmed THEN
                IF NEW.password_hash IS NULL OR NEW.display_name IS NULL
                   OR NEW.security_stamp IS NOT DISTINCT FROM OLD.security_stamp
                   OR NEW.concurrency_stamp IS NOT DISTINCT FROM OLD.concurrency_stamp THEN
                  RAISE EXCEPTION 'identity.users: activation needs a password, a display name and new stamps'
                    USING ERRCODE = 'check_violation';
                END IF;
              ELSIF NEW.password_hash IS NOT NULL OR NEW.display_name IS NOT NULL THEN
                RAISE EXCEPTION 'identity.users: a pending account receives a password or display name only by activation'
                  USING ERRCODE = 'check_violation';
              END IF;
              RETURN NEW;
            END
            $guard$;
            REVOKE ALL ON FUNCTION {{s}}."users_activation_guard"() FROM PUBLIC;
            CREATE TRIGGER "users_activation_guard" BEFORE UPDATE OF "email_confirmed", "password_hash", "display_name" ON {{s}}."users"
              FOR EACH ROW EXECUTE FUNCTION {{s}}."users_activation_guard"();
            ALTER TABLE {{s}}."users" ENABLE ALWAYS TRIGGER "users_activation_guard";
            """;
    }

    /// <summary>ADR-015 §3/§8: the pre-workspace email queue. No workspace_id; FK to the global account.</summary>
    public static string CreateOutboundMessages(string schema = Schema)
    {
        var s = TenantSql.Identifier(schema);
        return $"""
            CREATE TABLE {s}."outbound_messages" (
              "id" uuid NOT NULL,
              "user_id" uuid NOT NULL,
              "kind" varchar(48) NOT NULL,
              "recipient_email" varchar(256) NOT NULL,
              "locale" varchar(10) NOT NULL,
              "payload" bytea NOT NULL,
              "key_version" integer NOT NULL,
              "status" varchar(48) NOT NULL DEFAULT 'queued',
              "attempt_count" integer NOT NULL DEFAULT 0,
              "max_attempts" integer NOT NULL,
              "available_at" timestamptz NOT NULL DEFAULT now(),
              "lease_until" timestamptz,
              "lease_token" uuid,
              "last_error_code" varchar(64),
              "sent_at" timestamptz,
              "expires_at" timestamptz NOT NULL,
              "created_at" timestamptz NOT NULL DEFAULT now(),
              CONSTRAINT "pk_outbound_messages" PRIMARY KEY ("id"),
              CONSTRAINT "ck_outbound_messages_id_uuidv7" CHECK (COALESCE(uuid_extract_version("id"), 0) = 7),
              CONSTRAINT "ck_outbound_messages_kind" CHECK ("kind" IN ('email_verification', 'password_reset', 'email_change')),
              CONSTRAINT "ck_outbound_messages_status" CHECK ("status" IN ('queued', 'sending', 'sent', 'dead')),
              CONSTRAINT "ck_outbound_messages_attempts" CHECK ("attempt_count" >= 0 AND "max_attempts" > 0 AND "attempt_count" <= "max_attempts"),
              CONSTRAINT "ck_outbound_messages_sending_lease" CHECK ("status" <> 'sending' OR ("lease_token" IS NOT NULL AND "lease_until" IS NOT NULL)),
              CONSTRAINT "ck_outbound_messages_queued_attempt_left" CHECK ("status" <> 'queued' OR "attempt_count" < "max_attempts"),
              CONSTRAINT "fk_outbound_messages_users" FOREIGN KEY ("user_id") REFERENCES {s}."users" ("id") ON DELETE RESTRICT
            );
            CREATE INDEX "ix_outbound_messages_queued" ON {s}."outbound_messages" ("available_at", "id") WHERE "status" = 'queued';
            CREATE INDEX "ix_outbound_messages_sending" ON {s}."outbound_messages" ("lease_until", "id") WHERE "status" = 'sending';
            """;
    }

    /// <summary>ADR-015 §3: ENABLE + FORCE RLS and exactly these four single-role, single-command policies.</summary>
    public static string OutboundMessagePolicies(string schema = Schema)
    {
        var t = $"{TenantSql.Identifier(schema)}.\"outbound_messages\"";
        return $"""
            ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {t} FORCE ROW LEVEL SECURITY;
            CREATE POLICY "outbound_self_insert" ON {t} AS PERMISSIVE FOR INSERT TO "docrelay_control"
              WITH CHECK ("user_id" = {CurrentUserExpression} AND "status" = 'queued' AND "attempt_count" = 0);
            CREATE POLICY "outbound_self_select" ON {t} AS PERMISSIVE FOR SELECT TO "docrelay_control"
              USING ("user_id" = {CurrentUserExpression});
            CREATE POLICY "outbound_mailer_select" ON {t} AS PERMISSIVE FOR SELECT TO "docrelay_mailer"
              USING ("status" IN ('queued', 'sending') AND "expires_at" > now());
            CREATE POLICY "outbound_mailer_update" ON {t} AS PERMISSIVE FOR UPDATE TO "docrelay_mailer"
              USING ("status" IN ('queued', 'sending') AND "expires_at" > now())
              WITH CHECK ("status" IN ('queued', 'sending', 'sent', 'dead'));
            """;
    }

    /// <summary>Schema access: USAGE for the control and mailer roles only; the runtime role loses it.</summary>
    public static string SchemaAccess(string schema = Schema)
    {
        var s = TenantSql.Identifier(schema);
        return $"""
            GRANT USAGE ON SCHEMA {s} TO "docrelay_control", "docrelay_mailer";
            REVOKE USAGE ON SCHEMA {s} FROM "docrelay_app";
            """;
    }

    /// <summary>Reverse of <see cref="SchemaAccess"/> (migration Down): the F02 state of the schema.</summary>
    public static string RevokeSchemaAccess(string schema = Schema)
    {
        var s = TenantSql.Identifier(schema);
        return $"""
            REVOKE USAGE ON SCHEMA {s} FROM "docrelay_control", "docrelay_mailer";
            GRANT USAGE ON SCHEMA {s} TO "docrelay_app";
            """;
    }

    /// <summary>The exact column grants (owner decisions D1/D2). Nothing at table level, no DELETE anywhere.</summary>
    public static string Grants(string schema = Schema)
    {
        var s = TenantSql.Identifier(schema);
        static string Columns(IEnumerable<string> columns) => string.Join(", ", columns.Select(c => $"\"{c}\""));
        var lines = new List<string>();
        foreach (var (role, tables) in new[] { ("docrelay_control", ControlColumnGrants), ("docrelay_mailer", MailerColumnGrants) })
        {
            foreach (var (table, privileges) in tables)
            {
                foreach (var (privilege, columns) in privileges)
                {
                    lines.Add($"GRANT {privilege} ({Columns(columns)}) ON TABLE {s}.\"{table}\" TO \"{role}\";");
                }
            }
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// <c>docrelay_control</c> column privileges per table (owner decision D1 and ADR-015 §3), with the operation each
    /// serves:
    /// <list type="bullet">
    /// <item><c>users</c> SELECT: account lookup by normalized email/user name (uniqueness validation, resend) and by
    /// id (verification), confirmation state, stamps, locale. Never <c>password_hash</c>, phone, MFA, lockout, display
    /// name, time zone or timestamps.</item>
    /// <item><c>users</c> INSERT: the columns of a new, pending Identity account; never confirmation, password or
    /// display name (they default to false/NULL), nor created_at, lockout_end or phone_number.</item>
    /// <item><c>users</c> UPDATE: the one initial activation (confirmation, password, display name, stamps), restricted
    /// to that transition by <see cref="UsersActivationGuard"/> (Amendment A2).</item>
    /// <item><c>user_tokens</c>: read, create and replace the single persistent verification-token state (UPDATE of
    /// <c>value</c> only; no DELETE, so consumption is a state change).</item>
    /// <item><c>outbound_messages</c>: ADR-015 §3 exactly.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string[]>> ControlColumnGrants { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string[]>>(StringComparer.Ordinal)
        {
            [Users] = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["SELECT"] = ["id", "user_name", "normalized_user_name", "email", "normalized_email", "email_confirmed", "security_stamp", "concurrency_stamp", "locale"],
                // A2: no email_confirmed, password_hash or display_name, so every inserted account is pending.
                ["INSERT"] = ["id", "user_name", "normalized_user_name", "email", "normalized_email", "security_stamp",
                    "concurrency_stamp", "phone_number_confirmed", "two_factor_enabled", "lockout_enabled", "access_failed_count", "locale", "time_zone"],
                // A2: the initial activation writes the password and profile; users_activation_guard limits it to that one transition.
                ["UPDATE"] = ["email_confirmed", "password_hash", "display_name", "security_stamp", "concurrency_stamp"],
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
        };

    /// <summary><c>docrelay_mailer</c> column privileges (ADR-015 §3 exactly). Granted now; used from I01-T04.</summary>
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
