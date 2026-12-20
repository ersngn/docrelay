using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace DocRelay.Billing.Infrastructure.Persistence.Migrations;

/// <summary>
/// B01-T01 (design §5.2): the global catalogue (<c>plans</c>, <c>plan_versions</c>, <c>prices</c>) with its inactive SAD §11
/// revision-1 seed (OD-B01-1 b), and the tenant tables <c>subscriptions</c>, <c>entitlements</c>, <c>usage_accounts</c>,
/// <c>usage_reservations</c> (with <c>admission</c>) and <c>usage_ledger</c>, modelled by EF Core (keys, CHECKs, the partial
/// unique open-subscription and internal-trial indexes). Security is explicit, reviewed SQL in frozen scripts pinned by SHA-256
/// below: ENABLE + FORCE RLS with the canonical PUBLIC <c>tenant_scope</c> policy on each tenant table; the runtime grants
/// (catalogue SELECT only; column-level INSERT on subscriptions; the column UPDATEs the row locks and counters need; no DELETE,
/// no TRUNCATE); every tenant foreign key, registry and composite, <c>ON DELETE RESTRICT</c>. No data DML over another schema.
/// The <c>billing</c> schema already exists (InitialSchema). Down drops the tables in dependency order (their policies, grants
/// and keys with them).
/// </summary>
public partial class BillingTrialsAndUsage : Migration
{
    private const string Id = "20261220074059_BillingTrialsAndUsage";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(BillingTrialsAndUsage).Assembly, $"Billing/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "entitlements",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                subscription_id = table.Column<Guid>(type: "uuid", nullable: false),
                plan_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                active_collection_limit = table.Column<int>(type: "integer", nullable: false),
                seat_limit = table.Column<int>(type: "integer", nullable: false),
                storage_limit_bytes = table.Column<long>(type: "bigint", nullable: false),
                features = table.Column<string>(type: "jsonb", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_entitlements", x => x.id);
                table.UniqueConstraint("uq_billing_entitlements_workspace", x => x.workspace_id);
                table.UniqueConstraint("uq_billing_entitlements_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_entitlements_features", "jsonb_typeof(features) = 'object' AND jsonb_typeof(features -> 'operations') = 'array' AND jsonb_typeof(features -> 'storageOverageBasisPoints') = 'number' AND (features ->> 'storageOverageBasisPoints')::numeric BETWEEN 0 AND 10000");
                table.CheckConstraint("ck_entitlements_limits", "active_collection_limit >= 0 AND seat_limit >= 0 AND storage_limit_bytes >= 0");
                table.CheckConstraint("ck_entitlements_version", "version > 0");
            });

        migrationBuilder.CreateTable(
            name: "plans",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                active = table.Column<bool>(type: "boolean", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_plans", x => x.id);
                table.UniqueConstraint("uq_billing_plans_code", x => x.code);
                table.CheckConstraint("ck_plans_code", "code IN ('starter', 'professional', 'business')");
            });

        migrationBuilder.CreateTable(
            name: "subscriptions",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                price_id = table.Column<Guid>(type: "uuid", nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                provider_subscription_id = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: true),
                period_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                period_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                trial_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                grace_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                cancel_at_period_end = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                provider_updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_subscriptions", x => x.id);
                table.UniqueConstraint("uq_billing_subscriptions_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_subscriptions_period", "period_end > period_start");
                table.CheckConstraint("ck_subscriptions_status", "status IN ('trialing', 'active', 'past_due', 'suspended', 'cancelled', 'expired')");
                table.CheckConstraint("ck_subscriptions_trial_end", "status <> 'trialing' OR trial_end IS NOT NULL");
                table.CheckConstraint("ck_subscriptions_version", "version > 0");
            });

        migrationBuilder.CreateTable(
            name: "usage_accounts",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                dimension = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                committed = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                reserved = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_usage_accounts", x => x.id);
                table.UniqueConstraint("uq_billing_usage_accounts_dimension", x => new { x.workspace_id, x.dimension });
                table.UniqueConstraint("uq_billing_usage_accounts_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_usage_accounts_counters", "committed >= 0 AND reserved >= 0");
                table.CheckConstraint("ck_usage_accounts_dimension", "dimension IN ('seats', 'active_collections', 'storage_bytes')");
                table.CheckConstraint("ck_usage_accounts_version", "version > 0");
            });

        migrationBuilder.CreateTable(
            name: "usage_ledger",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                usage_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                reservation_id = table.Column<Guid>(type: "uuid", nullable: true),
                operation_key = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: false),
                committed_delta = table.Column<long>(type: "bigint", nullable: false),
                reserved_delta = table.Column<long>(type: "bigint", nullable: false),
                reason_code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_usage_ledger", x => x.id);
                table.UniqueConstraint("uq_billing_usage_ledger_operation_key", x => new { x.workspace_id, x.operation_key });
                table.UniqueConstraint("uq_billing_usage_ledger_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_usage_ledger_delta", "committed_delta <> 0 OR reserved_delta <> 0");
            });

        migrationBuilder.CreateTable(
            name: "usage_reservations",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                usage_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                idempotency_key = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: false),
                admission = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                quantity = table.Column<long>(type: "bigint", nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_usage_reservations", x => x.id);
                table.UniqueConstraint("uq_billing_usage_reservations_key", x => new { x.workspace_id, x.idempotency_key });
                table.UniqueConstraint("uq_billing_usage_reservations_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_usage_reservations_admission", "admission IN ('new_start', 'existing_delivery')");
                table.CheckConstraint("ck_usage_reservations_quantity", "quantity > 0");
                table.CheckConstraint("ck_usage_reservations_status", "status IN ('reserved', 'committed', 'released', 'expired')");
                table.CheckConstraint("ck_usage_reservations_version", "version > 0");
            });

        migrationBuilder.CreateTable(
            name: "plan_versions",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                plan_id = table.Column<Guid>(type: "uuid", nullable: false),
                revision = table.Column<int>(type: "integer", nullable: false),
                active_collection_limit = table.Column<int>(type: "integer", nullable: false),
                seat_limit = table.Column<int>(type: "integer", nullable: false),
                storage_limit_bytes = table.Column<long>(type: "bigint", nullable: false),
                features = table.Column<string>(type: "jsonb", nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_plan_versions", x => x.id);
                table.UniqueConstraint("uq_billing_plan_versions_revision", x => new { x.plan_id, x.revision });
                table.CheckConstraint("ck_plan_versions_features", "jsonb_typeof(features) = 'object' AND jsonb_typeof(features -> 'operations') = 'array' AND jsonb_typeof(features -> 'storageOverageBasisPoints') = 'number' AND (features ->> 'storageOverageBasisPoints')::numeric BETWEEN 0 AND 10000");
                table.CheckConstraint("ck_plan_versions_limits", "active_collection_limit >= 0 AND seat_limit >= 0 AND storage_limit_bytes >= 0");
                table.CheckConstraint("ck_plan_versions_revision", "revision > 0");
                table.ForeignKey(
                    name: "fk_billing_plan_versions_plan_id",
                    column: x => x.plan_id,
                    principalSchema: "billing",
                    principalTable: "plans",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "prices",
            schema: "billing",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                plan_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                region = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                currency = table.Column<string>(type: "char(3)", nullable: false),
                interval_code = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                amount_minor = table.Column<long>(type: "bigint", nullable: false),
                provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                provider_price_id = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: true),
                valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                valid_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_prices", x => x.id);
                table.UniqueConstraint("uq_billing_prices_validity", x => new { x.plan_version_id, x.region, x.interval_code, x.valid_from });
                table.CheckConstraint("ck_prices_amount", "amount_minor >= 0 AND amount_minor <= 1000000000000000");
                table.CheckConstraint("ck_prices_interval", "interval_code IN ('monthly', 'yearly')");
                table.CheckConstraint("ck_prices_region", "region IN ('tr', 'global')");
                table.CheckConstraint("ck_prices_region_currency", "(region = 'tr' AND currency = 'TRY') OR (region = 'global' AND currency = 'USD')");
                table.CheckConstraint("ck_prices_validity", "valid_to IS NULL OR valid_to > valid_from");
                table.ForeignKey(
                    name: "fk_billing_prices_plan_version_id",
                    column: x => x.plan_version_id,
                    principalSchema: "billing",
                    principalTable: "plan_versions",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.InsertData(
            schema: "billing",
            table: "plans",
            columns: new[] { "id", "active", "code", "created_at", "name" },
            values: new object[,]
            {
                { new Guid("023ae423-c7c7-53de-bb63-6caefa2f8d59"), false, "starter", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Starter" },
                { new Guid("36a73c8f-db29-5a56-991c-c4fd3406e2ba"), false, "business", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Business" },
                { new Guid("aca56d8e-ac8f-5ca3-abc5-b3edaa85ff27"), false, "professional", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Professional" }
            });

        migrationBuilder.InsertData(
            schema: "billing",
            table: "plan_versions",
            columns: new[] { "id", "active_collection_limit", "created_at", "features", "plan_id", "published_at", "revision", "seat_limit", "storage_limit_bytes" },
            values: new object[,]
            {
                { new Guid("66dd124e-e17b-57a4-af8b-474cfb8f1028"), 75, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "{\"operations\":[\"InviteMember\",\"AcceptInvitation\",\"CreateCollectionDraft\",\"SendCollection\",\"ReopenCollection\",\"CreateBatch\",\"RetryBatchItems\",\"InitializeUpload\"],\"storageOverageBasisPoints\":1000}", new Guid("aca56d8e-ac8f-5ca3-abc5-b3edaa85ff27"), new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), 1, 3, 25000000000L },
                { new Guid("7e620d46-92a0-569a-8589-d2f5c19e9461"), 15, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "{\"operations\":[\"InviteMember\",\"AcceptInvitation\",\"CreateCollectionDraft\",\"SendCollection\",\"ReopenCollection\",\"CreateBatch\",\"RetryBatchItems\",\"InitializeUpload\"],\"storageOverageBasisPoints\":1000}", new Guid("023ae423-c7c7-53de-bb63-6caefa2f8d59"), new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), 1, 1, 5000000000L },
                { new Guid("d28a435c-293d-5cc5-b1d6-1a3d13587140"), 250, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "{\"operations\":[\"InviteMember\",\"AcceptInvitation\",\"CreateCollectionDraft\",\"SendCollection\",\"ReopenCollection\",\"CreateBatch\",\"RetryBatchItems\",\"InitializeUpload\"],\"storageOverageBasisPoints\":1000}", new Guid("36a73c8f-db29-5a56-991c-c4fd3406e2ba"), new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), 1, 10, 100000000000L }
            });

        migrationBuilder.InsertData(
            schema: "billing",
            table: "prices",
            columns: new[] { "id", "amount_minor", "created_at", "currency", "interval_code", "plan_version_id", "provider", "provider_price_id", "region", "valid_from", "valid_to" },
            values: new object[,]
            {
                { new Guid("3b31f7a0-e4c9-55bc-ab91-2332d994e936"), 99900L, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "TRY", "monthly", new Guid("66dd124e-e17b-57a4-af8b-474cfb8f1028"), null, null, "tr", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null },
                { new Guid("59ac0095-b480-5bc4-80af-e09327d63c54"), 1900L, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "USD", "monthly", new Guid("7e620d46-92a0-569a-8589-d2f5c19e9461"), null, null, "global", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null },
                { new Guid("7ce61ae1-0279-5e5c-aaf3-0016ee939cf6"), 249000L, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "TRY", "monthly", new Guid("d28a435c-293d-5cc5-b1d6-1a3d13587140"), null, null, "tr", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null },
                { new Guid("b6cb4cd6-4e62-514f-9b14-9ffb88799d0d"), 4900L, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "USD", "monthly", new Guid("66dd124e-e17b-57a4-af8b-474cfb8f1028"), null, null, "global", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null },
                { new Guid("fc4b5e52-8202-5030-bbbe-fee42ad67f11"), 9900L, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "USD", "monthly", new Guid("d28a435c-293d-5cc5-b1d6-1a3d13587140"), null, null, "global", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null },
                { new Guid("fcb811f4-29ae-53d9-b076-948b871c1080"), 39900L, new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "TRY", "monthly", new Guid("7e620d46-92a0-569a-8589-d2f5c19e9461"), null, null, "tr", new DateTimeOffset(new DateTime(2026, 12, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null }
            });

        migrationBuilder.CreateIndex(
            name: "ix_billing_entitlements_plan_version_id",
            schema: "billing",
            table: "entitlements",
            column: "plan_version_id");

        migrationBuilder.CreateIndex(
            name: "ix_billing_entitlements_subscription_id",
            schema: "billing",
            table: "entitlements",
            columns: new[] { "workspace_id", "subscription_id" });

        migrationBuilder.CreateIndex(
            name: "ix_billing_subscriptions_price_id",
            schema: "billing",
            table: "subscriptions",
            column: "price_id");

        migrationBuilder.CreateIndex(
            name: "ux_billing_subscriptions_internal_trial",
            schema: "billing",
            table: "subscriptions",
            column: "workspace_id",
            unique: true,
            filter: "provider = 'docrelay'");

        migrationBuilder.CreateIndex(
            name: "ux_billing_subscriptions_open",
            schema: "billing",
            table: "subscriptions",
            column: "workspace_id",
            unique: true,
            filter: "ended_at IS NULL");

        migrationBuilder.CreateIndex(
            name: "ux_billing_subscriptions_provider",
            schema: "billing",
            table: "subscriptions",
            columns: new[] { "provider", "provider_subscription_id" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_billing_usage_ledger_account",
            schema: "billing",
            table: "usage_ledger",
            columns: new[] { "workspace_id", "usage_account_id" });

        migrationBuilder.CreateIndex(
            name: "ix_billing_usage_ledger_reservation",
            schema: "billing",
            table: "usage_ledger",
            columns: new[] { "workspace_id", "reservation_id" });

        migrationBuilder.CreateIndex(
            name: "ix_billing_usage_reservations_1",
            schema: "billing",
            table: "usage_reservations",
            columns: new[] { "workspace_id", "status", "expires_at" });

        migrationBuilder.CreateIndex(
            name: "ix_billing_usage_reservations_account",
            schema: "billing",
            table: "usage_reservations",
            columns: new[] { "workspace_id", "usage_account_id" });

        migrationBuilder.Sql(Script("010_row_level_security.up.sql", "9e2df605423cbd609f7feb59d84671954526dc09072b586b99266b3928743ffb"));
        migrationBuilder.Sql(Script("011_grants.up.sql", "2d3fdf0dee0b0081fb2bb6aa46c1e34e05f4c9a6399bbe8e3c9efde47c6b69a4"));
        migrationBuilder.Sql(Script("012_foreign_keys.up.sql", "68b3c97865bc06ca9c074969ea9bb058fca9bed065438e75a159e09d8a642c0f"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.DropTable(
            name: "usage_ledger",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "usage_reservations",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "usage_accounts",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "entitlements",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "subscriptions",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "prices",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "plan_versions",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "plans",
            schema: "billing");
    }
}
