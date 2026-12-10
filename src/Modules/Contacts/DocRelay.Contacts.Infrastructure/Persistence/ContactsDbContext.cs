using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Contacts.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>contacts</c> schema: <c>contacts.contacts</c> (C01, design §5.2). Security (RLS, grants, the registry foreign
/// key) is reviewed SQL in the frozen scripts of the <c>ContactDirectory</c> migration. Every write goes through
/// <c>ContactStore</c>, the only writer of <c>search_key</c> (I-7).
/// </summary>
public sealed class ContactsDbContext(DbContextOptions<ContactsDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "contacts";
    public const string ContactsTable = "contacts";

    /// <summary>The only object whose 23505 maps to <c>DUPLICATE_CONTACT</c> (I-5).</summary>
    public const string ActiveEmailUnique = "uq_contacts_contacts_active_email";

    public override string Schema => SchemaName;

    public DbSet<ContactRow> Contacts => Set<ContactRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<ContactRow>(e =>
        {
            e.ToTable(ContactsTable, t =>
            {
                t.HasCheckConstraint("ck_contacts_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                t.HasCheckConstraint("ck_contacts_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                t.HasCheckConstraint("ck_contacts_type", "type IN ('person', 'organization')");
                t.HasCheckConstraint("ck_contacts_version", "version > 0");
                t.HasCheckConstraint("ck_contacts_locale", "locale IN ('tr', 'en')");
                // D01: printable ASCII only, and the normalized key is the collation-independent ASCII lowercase (a Turkish ICU
                // default collation would otherwise turn 'I' into a dotless 'ı').
                t.HasCheckConstraint("ck_contacts_email_ascii", "(email COLLATE \"C\") ~ '^[!-~]+$'");
                t.HasCheckConstraint("ck_contacts_email_normalized", "email_normalized = lower(email COLLATE \"C\")");
            });

            e.HasKey(x => x.Id).HasName("pk_contacts");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Type).HasColumnName("type").HasMaxLength(48).IsRequired();
            e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(200).IsRequired();
            e.Property(x => x.SearchKey).HasColumnName("search_key").HasMaxLength(480).IsRequired();
            e.Property(x => x.Email).HasColumnName("email").HasMaxLength(256).IsRequired();
            e.Property(x => x.EmailNormalized).HasColumnName("email_normalized").HasMaxLength(256).IsRequired();
            e.Property(x => x.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired();
            e.Property(x => x.ExternalRef).HasColumnName("external_ref").HasMaxLength(120);
            e.Property(x => x.ArchivedAt).HasColumnName("archived_at");
            // Application-written values only (no database defaults), so the insert sends every column and needs no RETURNING.
            e.Property(x => x.Version).HasColumnName("version").ValueGeneratedNever().IsConcurrencyToken();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").ValueGeneratedNever();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();

            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_contacts_contacts_workspace_id");
            e.HasIndex(x => new { x.WorkspaceId, x.EmailNormalized }).HasDatabaseName("ix_contacts_contacts_1");
            e.HasIndex(x => new { x.WorkspaceId, x.UpdatedAt, x.Id }).HasDatabaseName("ix_contacts_contacts_2")
                .IsDescending(false, true, true);
            e.HasIndex(x => new { x.WorkspaceId, x.EmailNormalized }, ActiveEmailUnique).HasDatabaseName(ActiveEmailUnique)
                .IsUnique().HasFilter("archived_at IS NULL");
        });
    }
}

/// <summary>Persistence row of <c>contacts.contacts</c> (Database Design §08 plus <c>search_key</c>, C01 design §5.2).</summary>
public sealed class ContactRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public string Type { get; set; } = "";

    public string DisplayName { get; set; } = "";

    /// <summary>Written only by <c>ContactStore</c> from <see cref="DisplayName"/> (I-7; ARCH-04). Never exposed.</summary>
    public string SearchKey { get; set; } = "";

    public string Email { get; set; } = "";

    public string EmailNormalized { get; set; } = "";

    public string Locale { get; set; } = "";

    public string? ExternalRef { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }

    public long Version { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(ContactRow)} {{ {Id} }}";
}
