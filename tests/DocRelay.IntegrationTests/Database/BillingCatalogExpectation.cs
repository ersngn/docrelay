namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>billing</c> schema (B01 design §5.2; CAT-B, GR-1 at catalog level), owned by the tests
/// and independent of the code under test: it is not built from the migration, its scripts or any production helper (P1-B).
/// Captured once from PostgreSQL 17.8 after migrating <c>20261220074059_BillingTrialsAndUsage</c> and reviewed line by line
/// against the design:
/// <list type="bullet">
/// <item>the global catalogue <c>plans</c>, <c>plan_versions</c> (nullable <c>published_at</c>: null is unpublished), <c>prices</c>: no workspace column, no RLS (reviewed in
/// <see cref="CatalogInvariants.GlobalTablesWithoutRls"/>), the features, region/currency, interval, amount and validity CHECKs,
/// <c>UNIQUE (plan_version_id, region, interval_code, valid_from)</c>, and <b>SELECT only</b> for the runtime role;</item>
/// <item>the tenant tables <c>subscriptions</c>, <c>entitlements</c>, <c>usage_accounts</c>, <c>usage_reservations</c> (with
/// <c>admission</c>) and <c>usage_ledger</c>: the canonical <c>tenant_scope</c> policy, the registry FK, <c>UNIQUE (workspace_id,
/// id)</c> and composite FKs (<c>ON DELETE RESTRICT</c>), the open-subscription and one-internal-trial partial unique indexes,
/// the counter, quantity, status, admission and ledger-delta CHECKs;</item>
/// <item>the runtime grants: SELECT and column-level INSERT of the eleven provisioning columns on subscriptions (no UPDATE);
/// SELECT, INSERT and only the column UPDATEs that row locks and counters need (<c>entitlements(version)</c>,
/// <c>usage_accounts(committed, reserved, version)</c>, <c>usage_reservations(status, version)</c>); append-only ledger; no
/// DELETE, no TRUNCATE; no grant to any other role.</item>
/// </list>
/// A deliberate change edits this file in the same reviewed change as the migration.
/// </summary>
internal static class BillingCatalogExpectation
{
    public const string Schema = "billing";

    /// <summary>Every column: <c>table|position|name|type|not null|default</c> (PostgreSQL deparse).</summary>
    public static IReadOnlySet<string> Columns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "entitlements|10|created_at|timestamp with time zone|t|",
        "entitlements|1|id|uuid|t|",
        "entitlements|2|workspace_id|uuid|t|",
        "entitlements|3|subscription_id|uuid|t|",
        "entitlements|4|plan_version_id|uuid|t|",
        "entitlements|5|active_collection_limit|integer|t|",
        "entitlements|6|seat_limit|integer|t|",
        "entitlements|7|storage_limit_bytes|bigint|t|",
        "entitlements|8|features|jsonb|t|",
        "entitlements|9|version|bigint|t|1",
        "plan_versions|1|id|uuid|t|",
        "plan_versions|2|plan_id|uuid|t|",
        "plan_versions|3|revision|integer|t|",
        "plan_versions|4|active_collection_limit|integer|t|",
        "plan_versions|5|seat_limit|integer|t|",
        "plan_versions|6|storage_limit_bytes|bigint|t|",
        "plan_versions|7|features|jsonb|t|",
        "plan_versions|8|published_at|timestamp with time zone|f|",
        "plan_versions|9|created_at|timestamp with time zone|t|",
        "plans|1|id|uuid|t|",
        "plans|2|code|character varying(50)|t|",
        "plans|3|name|character varying(80)|t|",
        "plans|4|active|boolean|t|",
        "plans|5|created_at|timestamp with time zone|t|",
        "prices|10|valid_to|timestamp with time zone|f|",
        "prices|11|created_at|timestamp with time zone|t|",
        "prices|1|id|uuid|t|",
        "prices|2|plan_version_id|uuid|t|",
        "prices|3|region|character varying(48)|t|",
        "prices|4|currency|character(3)|t|",
        "prices|5|interval_code|character varying(48)|t|",
        "prices|6|amount_minor|bigint|t|",
        "prices|7|provider|character varying(40)|f|",
        "prices|8|provider_price_id|character varying(180)|f|",
        "prices|9|valid_from|timestamp with time zone|t|",
        "subscriptions|10|grace_until|timestamp with time zone|f|",
        "subscriptions|11|cancel_at_period_end|boolean|t|false",
        "subscriptions|12|ended_at|timestamp with time zone|f|",
        "subscriptions|13|provider_updated_at|timestamp with time zone|f|",
        "subscriptions|14|version|bigint|t|1",
        "subscriptions|15|created_at|timestamp with time zone|t|",
        "subscriptions|1|id|uuid|t|",
        "subscriptions|2|workspace_id|uuid|t|",
        "subscriptions|3|price_id|uuid|t|",
        "subscriptions|4|status|character varying(48)|t|",
        "subscriptions|5|provider|character varying(40)|t|",
        "subscriptions|6|provider_subscription_id|character varying(180)|f|",
        "subscriptions|7|period_start|timestamp with time zone|t|",
        "subscriptions|8|period_end|timestamp with time zone|t|",
        "subscriptions|9|trial_end|timestamp with time zone|f|",
        "usage_accounts|1|id|uuid|t|",
        "usage_accounts|2|workspace_id|uuid|t|",
        "usage_accounts|3|dimension|character varying(48)|t|",
        "usage_accounts|4|committed|bigint|t|0",
        "usage_accounts|5|reserved|bigint|t|0",
        "usage_accounts|6|version|bigint|t|1",
        "usage_accounts|7|created_at|timestamp with time zone|t|",
        "usage_ledger|1|id|uuid|t|",
        "usage_ledger|2|workspace_id|uuid|t|",
        "usage_ledger|3|usage_account_id|uuid|t|",
        "usage_ledger|4|reservation_id|uuid|f|",
        "usage_ledger|5|operation_key|character varying(180)|t|",
        "usage_ledger|6|committed_delta|bigint|t|",
        "usage_ledger|7|reserved_delta|bigint|t|",
        "usage_ledger|8|reason_code|character varying(80)|t|",
        "usage_ledger|9|created_at|timestamp with time zone|t|",
        "usage_reservations|10|version|bigint|t|1",
        "usage_reservations|11|created_at|timestamp with time zone|t|",
        "usage_reservations|1|id|uuid|t|",
        "usage_reservations|2|workspace_id|uuid|t|",
        "usage_reservations|3|usage_account_id|uuid|t|",
        "usage_reservations|4|resource_id|uuid|t|",
        "usage_reservations|5|idempotency_key|character varying(180)|t|",
        "usage_reservations|6|admission|character varying(48)|t|",
        "usage_reservations|7|quantity|bigint|t|",
        "usage_reservations|8|status|character varying(48)|t|",
        "usage_reservations|9|expires_at|timestamp with time zone|f|",
    };

    /// <summary>Every constraint: <c>table|name|definition</c>.</summary>
    public static IReadOnlySet<string> Constraints { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "entitlements|ck_entitlements_features|CHECK (((jsonb_typeof(features) = 'object'::text) AND (jsonb_typeof((features -> 'operations'::text)) = 'array'::text) AND (jsonb_typeof((features -> 'storageOverageBasisPoints'::text)) = 'number'::text) AND ((((features ->> 'storageOverageBasisPoints'::text))::numeric >= (0)::numeric) AND (((features ->> 'storageOverageBasisPoints'::text))::numeric <= (10000)::numeric))))",
        "entitlements|ck_entitlements_limits|CHECK (((active_collection_limit >= 0) AND (seat_limit >= 0) AND (storage_limit_bytes >= 0)))",
        "entitlements|ck_entitlements_version|CHECK ((version > 0))",
        "entitlements|fk_billing_entitlements_plan_version_id|FOREIGN KEY (plan_version_id) REFERENCES billing.plan_versions(id) ON DELETE RESTRICT",
        "entitlements|fk_billing_entitlements_subscription_id|FOREIGN KEY (workspace_id, subscription_id) REFERENCES billing.subscriptions(workspace_id, id) ON DELETE RESTRICT",
        "entitlements|fk_billing_entitlements_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "entitlements|pk_entitlements|PRIMARY KEY (id)",
        "entitlements|uq_billing_entitlements_workspace_id|UNIQUE (workspace_id, id)",
        "entitlements|uq_billing_entitlements_workspace|UNIQUE (workspace_id)",
        "plan_versions|ck_plan_versions_features|CHECK (((jsonb_typeof(features) = 'object'::text) AND (jsonb_typeof((features -> 'operations'::text)) = 'array'::text) AND (jsonb_typeof((features -> 'storageOverageBasisPoints'::text)) = 'number'::text) AND ((((features ->> 'storageOverageBasisPoints'::text))::numeric >= (0)::numeric) AND (((features ->> 'storageOverageBasisPoints'::text))::numeric <= (10000)::numeric))))",
        "plan_versions|ck_plan_versions_limits|CHECK (((active_collection_limit >= 0) AND (seat_limit >= 0) AND (storage_limit_bytes >= 0)))",
        "plan_versions|ck_plan_versions_revision|CHECK ((revision > 0))",
        "plan_versions|fk_billing_plan_versions_plan_id|FOREIGN KEY (plan_id) REFERENCES billing.plans(id) ON DELETE RESTRICT",
        "plan_versions|pk_plan_versions|PRIMARY KEY (id)",
        "plan_versions|uq_billing_plan_versions_revision|UNIQUE (plan_id, revision)",
        "plans|ck_plans_code|CHECK (((code)::text = ANY ((ARRAY['starter'::character varying, 'professional'::character varying, 'business'::character varying])::text[])))",
        "plans|pk_plans|PRIMARY KEY (id)",
        "plans|uq_billing_plans_code|UNIQUE (code)",
        "prices|ck_prices_amount|CHECK (((amount_minor >= 0) AND (amount_minor <= '1000000000000000'::bigint)))",
        "prices|ck_prices_interval|CHECK (((interval_code)::text = ANY ((ARRAY['monthly'::character varying, 'yearly'::character varying])::text[])))",
        "prices|ck_prices_region_currency|CHECK (((((region)::text = 'tr'::text) AND (currency = 'TRY'::bpchar)) OR (((region)::text = 'global'::text) AND (currency = 'USD'::bpchar))))",
        "prices|ck_prices_region|CHECK (((region)::text = ANY ((ARRAY['tr'::character varying, 'global'::character varying])::text[])))",
        "prices|ck_prices_validity|CHECK (((valid_to IS NULL) OR (valid_to > valid_from)))",
        "prices|fk_billing_prices_plan_version_id|FOREIGN KEY (plan_version_id) REFERENCES billing.plan_versions(id) ON DELETE RESTRICT",
        "prices|pk_prices|PRIMARY KEY (id)",
        "prices|uq_billing_prices_validity|UNIQUE (plan_version_id, region, interval_code, valid_from)",
        "subscriptions|ck_subscriptions_period|CHECK ((period_end > period_start))",
        "subscriptions|ck_subscriptions_status|CHECK (((status)::text = ANY ((ARRAY['trialing'::character varying, 'active'::character varying, 'past_due'::character varying, 'suspended'::character varying, 'cancelled'::character varying, 'expired'::character varying])::text[])))",
        "subscriptions|ck_subscriptions_trial_end|CHECK ((((status)::text <> 'trialing'::text) OR (trial_end IS NOT NULL)))",
        "subscriptions|ck_subscriptions_version|CHECK ((version > 0))",
        "subscriptions|fk_billing_subscriptions_price_id|FOREIGN KEY (price_id) REFERENCES billing.prices(id) ON DELETE RESTRICT",
        "subscriptions|fk_billing_subscriptions_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "subscriptions|pk_subscriptions|PRIMARY KEY (id)",
        "subscriptions|uq_billing_subscriptions_workspace_id|UNIQUE (workspace_id, id)",
        "usage_accounts|ck_usage_accounts_counters|CHECK (((committed >= 0) AND (reserved >= 0)))",
        "usage_accounts|ck_usage_accounts_dimension|CHECK (((dimension)::text = ANY ((ARRAY['seats'::character varying, 'active_collections'::character varying, 'storage_bytes'::character varying])::text[])))",
        "usage_accounts|ck_usage_accounts_version|CHECK ((version > 0))",
        "usage_accounts|fk_billing_usage_accounts_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "usage_accounts|pk_usage_accounts|PRIMARY KEY (id)",
        "usage_accounts|uq_billing_usage_accounts_dimension|UNIQUE (workspace_id, dimension)",
        "usage_accounts|uq_billing_usage_accounts_workspace_id|UNIQUE (workspace_id, id)",
        "usage_ledger|ck_usage_ledger_delta|CHECK (((committed_delta <> 0) OR (reserved_delta <> 0)))",
        "usage_ledger|fk_billing_usage_ledger_reservation_id|FOREIGN KEY (workspace_id, reservation_id) REFERENCES billing.usage_reservations(workspace_id, id) ON DELETE RESTRICT",
        "usage_ledger|fk_billing_usage_ledger_usage_account_id|FOREIGN KEY (workspace_id, usage_account_id) REFERENCES billing.usage_accounts(workspace_id, id) ON DELETE RESTRICT",
        "usage_ledger|fk_billing_usage_ledger_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "usage_ledger|pk_usage_ledger|PRIMARY KEY (id)",
        "usage_ledger|uq_billing_usage_ledger_operation_key|UNIQUE (workspace_id, operation_key)",
        "usage_ledger|uq_billing_usage_ledger_workspace_id|UNIQUE (workspace_id, id)",
        "usage_reservations|ck_usage_reservations_admission|CHECK (((admission)::text = ANY ((ARRAY['new_start'::character varying, 'existing_delivery'::character varying])::text[])))",
        "usage_reservations|ck_usage_reservations_quantity|CHECK ((quantity > 0))",
        "usage_reservations|ck_usage_reservations_status|CHECK (((status)::text = ANY ((ARRAY['reserved'::character varying, 'committed'::character varying, 'released'::character varying, 'expired'::character varying])::text[])))",
        "usage_reservations|ck_usage_reservations_version|CHECK ((version > 0))",
        "usage_reservations|fk_billing_usage_reservations_usage_account_id|FOREIGN KEY (workspace_id, usage_account_id) REFERENCES billing.usage_accounts(workspace_id, id) ON DELETE RESTRICT",
        "usage_reservations|fk_billing_usage_reservations_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "usage_reservations|pk_usage_reservations|PRIMARY KEY (id)",
        "usage_reservations|uq_billing_usage_reservations_key|UNIQUE (workspace_id, idempotency_key)",
        "usage_reservations|uq_billing_usage_reservations_workspace_id|UNIQUE (workspace_id, id)",
    };

    /// <summary>Every index: <c>table|name|definition</c>.</summary>
    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "entitlements|ix_billing_entitlements_plan_version_id|CREATE INDEX ix_billing_entitlements_plan_version_id ON billing.entitlements USING btree (plan_version_id)",
        "entitlements|ix_billing_entitlements_subscription_id|CREATE INDEX ix_billing_entitlements_subscription_id ON billing.entitlements USING btree (workspace_id, subscription_id)",
        "entitlements|pk_entitlements|CREATE UNIQUE INDEX pk_entitlements ON billing.entitlements USING btree (id)",
        "entitlements|uq_billing_entitlements_workspace_id|CREATE UNIQUE INDEX uq_billing_entitlements_workspace_id ON billing.entitlements USING btree (workspace_id, id)",
        "entitlements|uq_billing_entitlements_workspace|CREATE UNIQUE INDEX uq_billing_entitlements_workspace ON billing.entitlements USING btree (workspace_id)",
        "plan_versions|pk_plan_versions|CREATE UNIQUE INDEX pk_plan_versions ON billing.plan_versions USING btree (id)",
        "plan_versions|uq_billing_plan_versions_revision|CREATE UNIQUE INDEX uq_billing_plan_versions_revision ON billing.plan_versions USING btree (plan_id, revision)",
        "plans|pk_plans|CREATE UNIQUE INDEX pk_plans ON billing.plans USING btree (id)",
        "plans|uq_billing_plans_code|CREATE UNIQUE INDEX uq_billing_plans_code ON billing.plans USING btree (code)",
        "prices|pk_prices|CREATE UNIQUE INDEX pk_prices ON billing.prices USING btree (id)",
        "prices|uq_billing_prices_validity|CREATE UNIQUE INDEX uq_billing_prices_validity ON billing.prices USING btree (plan_version_id, region, interval_code, valid_from)",
        "subscriptions|ix_billing_subscriptions_price_id|CREATE INDEX ix_billing_subscriptions_price_id ON billing.subscriptions USING btree (price_id)",
        "subscriptions|pk_subscriptions|CREATE UNIQUE INDEX pk_subscriptions ON billing.subscriptions USING btree (id)",
        "subscriptions|uq_billing_subscriptions_workspace_id|CREATE UNIQUE INDEX uq_billing_subscriptions_workspace_id ON billing.subscriptions USING btree (workspace_id, id)",
        "subscriptions|ux_billing_subscriptions_internal_trial|CREATE UNIQUE INDEX ux_billing_subscriptions_internal_trial ON billing.subscriptions USING btree (workspace_id) WHERE ((provider)::text = 'docrelay'::text)",
        "subscriptions|ux_billing_subscriptions_open|CREATE UNIQUE INDEX ux_billing_subscriptions_open ON billing.subscriptions USING btree (workspace_id) WHERE (ended_at IS NULL)",
        "subscriptions|ux_billing_subscriptions_provider|CREATE UNIQUE INDEX ux_billing_subscriptions_provider ON billing.subscriptions USING btree (provider, provider_subscription_id)",
        "usage_accounts|pk_usage_accounts|CREATE UNIQUE INDEX pk_usage_accounts ON billing.usage_accounts USING btree (id)",
        "usage_accounts|uq_billing_usage_accounts_dimension|CREATE UNIQUE INDEX uq_billing_usage_accounts_dimension ON billing.usage_accounts USING btree (workspace_id, dimension)",
        "usage_accounts|uq_billing_usage_accounts_workspace_id|CREATE UNIQUE INDEX uq_billing_usage_accounts_workspace_id ON billing.usage_accounts USING btree (workspace_id, id)",
        "usage_ledger|ix_billing_usage_ledger_account|CREATE INDEX ix_billing_usage_ledger_account ON billing.usage_ledger USING btree (workspace_id, usage_account_id)",
        "usage_ledger|ix_billing_usage_ledger_reservation|CREATE INDEX ix_billing_usage_ledger_reservation ON billing.usage_ledger USING btree (workspace_id, reservation_id)",
        "usage_ledger|pk_usage_ledger|CREATE UNIQUE INDEX pk_usage_ledger ON billing.usage_ledger USING btree (id)",
        "usage_ledger|uq_billing_usage_ledger_operation_key|CREATE UNIQUE INDEX uq_billing_usage_ledger_operation_key ON billing.usage_ledger USING btree (workspace_id, operation_key)",
        "usage_ledger|uq_billing_usage_ledger_workspace_id|CREATE UNIQUE INDEX uq_billing_usage_ledger_workspace_id ON billing.usage_ledger USING btree (workspace_id, id)",
        "usage_reservations|ix_billing_usage_reservations_1|CREATE INDEX ix_billing_usage_reservations_1 ON billing.usage_reservations USING btree (workspace_id, status, expires_at)",
        "usage_reservations|ix_billing_usage_reservations_account|CREATE INDEX ix_billing_usage_reservations_account ON billing.usage_reservations USING btree (workspace_id, usage_account_id)",
        "usage_reservations|pk_usage_reservations|CREATE UNIQUE INDEX pk_usage_reservations ON billing.usage_reservations USING btree (id)",
        "usage_reservations|uq_billing_usage_reservations_key|CREATE UNIQUE INDEX uq_billing_usage_reservations_key ON billing.usage_reservations USING btree (workspace_id, idempotency_key)",
        "usage_reservations|uq_billing_usage_reservations_workspace_id|CREATE UNIQUE INDEX uq_billing_usage_reservations_workspace_id ON billing.usage_reservations USING btree (workspace_id, id)",
    };

    /// <summary>Every policy: <c>table|name|permissive|command|roles|using=…|check=…</c>.</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "entitlements|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "subscriptions|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "usage_accounts|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "usage_ledger|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "usage_reservations|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
    };

    /// <summary>Table privileges of roles other than the owner.</summary>
    public static IReadOnlySet<string> TableGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "entitlements|docrelay_app|INSERT",
        "entitlements|docrelay_app|SELECT",
        "plan_versions|docrelay_app|SELECT",
        "plans|docrelay_app|SELECT",
        "prices|docrelay_app|SELECT",
        "subscriptions|docrelay_app|SELECT",
        "usage_accounts|docrelay_app|INSERT",
        "usage_accounts|docrelay_app|SELECT",
        "usage_ledger|docrelay_app|INSERT",
        "usage_ledger|docrelay_app|SELECT",
        "usage_reservations|docrelay_app|INSERT",
        "usage_reservations|docrelay_app|SELECT",
    };

    /// <summary>Security review L-4: the schema has no trigger and no function; a new one (for example a SECURITY DEFINER
    /// function) must be reviewed and pinned here.</summary>
    public static IReadOnlySet<string> Triggers { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Security review L-4: see <see cref="Triggers"/>.</summary>
    public static IReadOnlySet<string> Functions { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Column privileges of roles other than the owner.</summary>
    public static IReadOnlySet<string> ColumnGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "entitlements|version|docrelay_app|UPDATE",
        "subscriptions|cancel_at_period_end|docrelay_app|INSERT",
        "subscriptions|created_at|docrelay_app|INSERT",
        "subscriptions|id|docrelay_app|INSERT",
        "subscriptions|period_end|docrelay_app|INSERT",
        "subscriptions|period_start|docrelay_app|INSERT",
        "subscriptions|price_id|docrelay_app|INSERT",
        "subscriptions|provider|docrelay_app|INSERT",
        "subscriptions|status|docrelay_app|INSERT",
        "subscriptions|trial_end|docrelay_app|INSERT",
        "subscriptions|version|docrelay_app|INSERT",
        "subscriptions|workspace_id|docrelay_app|INSERT",
        "usage_accounts|committed|docrelay_app|UPDATE",
        "usage_accounts|reserved|docrelay_app|UPDATE",
        "usage_accounts|version|docrelay_app|UPDATE",
        "usage_reservations|status|docrelay_app|UPDATE",
        "usage_reservations|version|docrelay_app|UPDATE",
    };
}
