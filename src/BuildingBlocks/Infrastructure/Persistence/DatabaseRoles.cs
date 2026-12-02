namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Fixed PostgreSQL role names (ADR-013). Roles are created by <c>infra/db/bootstrap-roles.sql</c>
/// (cluster administrator / IaC), never by application code or migrations.
/// </summary>
public static class DatabaseRoles
{
    /// <summary>LOGIN role used only by the DocRelay.Migrator one-shot job; owns schemas and tables (DDL).</summary>
    public const string Migrator = "docrelay_migrator";

    /// <summary>LOGIN role used by API and Worker; no ownership, no DDL, NOSUPERUSER, NOBYPASSRLS.</summary>
    public const string Runtime = "docrelay_app";

    /// <summary>LOGIN role used only by the Worker to claim global queue metadata (ADR-016); no tenant table privileges.</summary>
    public const string Scheduler = "docrelay_scheduler";

    /// <summary>
    /// LOGIN role for API control-plane commands (ADR-015 §2): global Identity accounts and, from W01, the workspace
    /// directory. Column grants only; NOBYPASSRLS; no tenant-table privilege.
    /// </summary>
    public const string Control = "docrelay_control";

    /// <summary>LOGIN role for the Worker's pre-workspace email relay (ADR-015 §2, I01-T04); outbound delivery columns only.</summary>
    public const string Mailer = "docrelay_mailer";
}
