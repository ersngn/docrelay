using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Templates.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>templates</c> schema (T02 design §6.1): <c>templates</c>, <c>template_versions</c> (draft and published
/// revisions; the description lives on the draft revision, OD-T02-13 M1) and <c>template_fields</c>. EF Core models the
/// tables, keys, CHECKs and indexes. Security (FORCE RLS, the restrictive draft-only policies, the least-privilege grants)
/// and every foreign key are reviewed SQL in the frozen scripts of the <c>TemplateLibrary</c> migration. Rows are written
/// only by <c>TemplateStore</c>, and only from canonical codec outcomes or stored-reader output (O-ALL-1).
/// </summary>
public sealed class TemplatesDbContext(DbContextOptions<TemplatesDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    /// <summary>
    /// EF's own command-error, query-iteration and save-failure events are logged at Debug for this context: an expected statement timeout (PRE-TO, 503) and the
    /// open-draft 23505 (409) are results, not errors. Unexpected faults still propagate and are logged once by the exception
    /// handler (T02 design §10.10). Only those two outcomes may be caught in this module (SQLSTATE 57014 in the store's bounded
    /// reads, 23505 of the open-draft index in <c>InsertDraftAsync</c>); catching anything else would hide it, because EF's own
    /// event is no longer at Error (security review N-2; a denial's single Error event is pinned by DENY-1).
    /// </summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ConfigureWarnings(static w => w.Log(
            (Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandError, Microsoft.Extensions.Logging.LogLevel.Debug),
            (Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.QueryIterationFailed, Microsoft.Extensions.Logging.LogLevel.Debug),
            (Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.SaveChangesFailed, Microsoft.Extensions.Logging.LogLevel.Debug)));
    }

    public const string SchemaName = "templates";
    public const string TemplatesTable = "templates";
    public const string VersionsTable = "template_versions";
    public const string FieldsTable = "template_fields";

    /// <summary>The single open draft per template (design §6.1); its 23505 is the only one mapped to 409 <c>STATE_CONFLICT</c>.</summary>
    public const string OpenDraftUnique = "ux_templates_template_versions_open_draft";

    public override string Schema => SchemaName;

    public DbSet<TemplateRow> Templates => Set<TemplateRow>();

    public DbSet<TemplateVersionRow> Versions => Set<TemplateVersionRow>();

    public DbSet<TemplateFieldRow> Fields => Set<TemplateFieldRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<TemplateRow>(e =>
        {
            e.ToTable(TemplatesTable, t =>
            {
                t.HasCheckConstraint("ck_templates_status", "status IN ('draft', 'published', 'archived')");
                t.HasCheckConstraint("ck_templates_version", "version > 0");
                // T03 (I-3): never published ⇔ no pointer; published ⇒ a pointer; archived keeps whatever it had.
                t.HasCheckConstraint("ck_templates_pointer_state",
                    "(status = 'draft' AND current_published_version_id IS NULL) OR (status = 'published' AND current_published_version_id IS NOT NULL) OR status = 'archived'");
            });

            e.HasKey(x => x.Id).HasName("pk_templates");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(160).IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired();
            e.Property(x => x.CurrentPublishedVersionId).HasColumnName("current_published_version_id");
            // API §7: database default 1; the application always writes the value (no RETURNING needed).
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).ValueGeneratedNever().IsConcurrencyToken();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").ValueGeneratedNever();

            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_templates_templates_workspace_id");
            e.HasIndex(x => new { x.WorkspaceId, x.Status, x.UpdatedAt, x.Id }).HasDatabaseName("ix_templates_templates_1")
                .IsDescending(false, false, true, true);
        });

        modelBuilder.Entity<TemplateVersionRow>(e =>
        {
            e.ToTable(VersionsTable, t =>
            {
                t.HasCheckConstraint("ck_template_versions_revision", "revision > 0");
                t.HasCheckConstraint("ck_template_versions_status", "status IN ('draft', 'published', 'archived')");
                // T03 (I-2): a draft has neither a publish time nor a name snapshot; a published version has both. Versions are
                // never archived (template archive is template-level only), so ck_template_versions_status's 'archived' is unreachable.
                t.HasCheckConstraint("ck_template_versions_state",
                    "(status = 'draft' AND published_at IS NULL AND name IS NULL) OR (status = 'published' AND published_at IS NOT NULL AND name IS NOT NULL)");
                t.HasCheckConstraint("ck_template_versions_configuration_version", "configuration_version = 1");
                t.HasCheckConstraint("ck_template_versions_version", "version > 0");
            });

            e.HasKey(x => x.Id).HasName("pk_template_versions");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.TemplateId).HasColumnName("template_id").IsRequired();
            e.Property(x => x.Revision).HasColumnName("revision").IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired();
            e.Property(x => x.PublishedAt).HasColumnName("published_at");
            e.Property(x => x.ConfigurationVersion).HasColumnName("configuration_version").HasDefaultValue((short)1).ValueGeneratedNever();
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).ValueGeneratedNever().IsConcurrencyToken();
            e.Property(x => x.Description).HasColumnName("description").HasMaxLength(2000);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(160);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();

            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_templates_template_versions_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.TemplateId, x.Revision }).HasName("uq_templates_template_versions_revision");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.TemplateId, x.Id }).HasName("uq_templates_template_versions_template_id");
            e.HasIndex(x => new { x.WorkspaceId, x.TemplateId, x.Status }).HasDatabaseName("ix_templates_template_versions_1");
            e.HasIndex(x => new { x.WorkspaceId, x.TemplateId }, OpenDraftUnique).HasDatabaseName(OpenDraftUnique)
                .IsUnique().HasFilter("status = 'draft'");
        });

        modelBuilder.Entity<TemplateFieldRow>(e =>
        {
            e.ToTable(FieldsTable, t =>
            {
                t.HasCheckConstraint("ck_template_fields_type",
                    "type IN ('file', 'short_text', 'long_text', 'number', 'date', 'single_choice')");
                t.HasCheckConstraint("ck_template_fields_position", "position >= 0 AND position <= 99");
                t.HasCheckConstraint("ck_template_fields_config", "jsonb_typeof(config) = 'object'");
            });

            e.HasKey(x => x.Id).HasName("pk_template_fields");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.TemplateVersionId).HasColumnName("template_version_id").IsRequired();
            e.Property(x => x.FieldKey).HasColumnName("field_key").HasMaxLength(80).IsRequired();
            e.Property(x => x.Label).HasColumnName("label").HasMaxLength(160).IsRequired();
            e.Property(x => x.HelpText).HasColumnName("help_text").HasMaxLength(2000);
            e.Property(x => x.Type).HasColumnName("type").HasMaxLength(48).IsRequired();
            e.Property(x => x.IsRequired).HasColumnName("is_required").IsRequired();
            e.Property(x => x.Position).HasColumnName("position").IsRequired();
            // O-T02-6: no database default for config.
            e.Property(x => x.Config).HasColumnName("config").HasColumnType("jsonb").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();

            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_templates_template_fields_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.TemplateVersionId, x.FieldKey }).HasName("uq_templates_template_fields_field_key");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.TemplateVersionId, x.Position }).HasName("uq_templates_template_fields_position");
        });
    }
}

/// <summary>Persistence row of <c>templates.templates</c> (design §6.1). The description lives on the draft revision (§6.7).</summary>
public sealed class TemplateRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public string Name { get; set; } = "";

    public string Status { get; set; } = "";

    public Guid? CurrentPublishedVersionId { get; set; }

    public long Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public override string ToString() => $"{nameof(TemplateRow)} {{ {Id} }}";
}

/// <summary>Persistence row of <c>templates.template_versions</c> (design §6.1, §6.7).</summary>
public sealed class TemplateVersionRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid TemplateId { get; set; }

    public int Revision { get; set; }

    public string Status { get; set; } = "";

    public DateTimeOffset? PublishedAt { get; set; }

    public short ConfigurationVersion { get; set; }

    public long Version { get; set; }

    public string? Description { get; set; }

    /// <summary>T03: the name snapshot of a published version (OD-T02-6); null for a draft.</summary>
    public string? Name { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(TemplateVersionRow)} {{ {Id} }}";
}

/// <summary>Persistence row of <c>templates.template_fields</c> (design §6.1). <see cref="Config"/> is a canonical config string.</summary>
public sealed class TemplateFieldRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid TemplateVersionId { get; set; }

    public string FieldKey { get; set; } = "";

    public string Label { get; set; } = "";

    public string? HelpText { get; set; }

    public string Type { get; set; } = "";

    public bool IsRequired { get; set; }

    public int Position { get; set; }

    public string Config { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(TemplateFieldRow)} {{ {Id} }}";
}
