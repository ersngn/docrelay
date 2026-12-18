using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// Synthetic Templates rows written through the administrator connection (a superuser of the test container, which bypasses
/// RLS and the restrictive policies). This is the test-only seeding path of design CF-5 / OD-T02-7: published versions exist
/// only through it before T03; no migration or production path can write them.
/// </summary>
internal static class TemplateFixtures
{
    /// <summary>A canonical version-1 short-text config (a valid stored reader input).</summary>
    public const string ShortTextConfig = """{"maxLength":200,"minLength":0,"schemaVersion":1}""";

    public static async Task<Guid> SeedTemplateAsync(IDatabaseEndpoints db, Guid workspace, string name = "Synthetic template", string status = "draft")
    {
        var id = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO templates.templates (id, workspace_id, name, status, current_published_version_id, version, created_at, updated_at)
            VALUES ($1, $2, $3, $4, NULL, 1, now(), now())
            """, id, workspace, name, status);
        return id;
    }

    public static async Task<Guid> SeedVersionAsync(
        IDatabaseEndpoints db, Guid workspace, Guid template, int revision, bool published, string? description = null)
    {
        var id = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO templates.template_versions (id, workspace_id, template_id, revision, status, published_at, configuration_version, version, description, created_at)
            VALUES ($1, $2, $3, $4, 'draft', NULL, 1, 1, $5, now())
            """, id, workspace, template, revision, (object?)description ?? DBNull.Value);
        if (published)
        {
            await PromoteAsync(db, template, id);
        }

        return id;
    }

    /// <summary>
    /// Test-only promotion of a seeded draft (T03: fields are seeded first, because the field-write guard refuses fields of a
    /// published version even to the administrator): status, publish time and the name snapshot, then the template's pointer.
    /// </summary>
    public static async Task PromoteAsync(IDatabaseEndpoints db, Guid template, Guid version)
    {
        await Admin.ExecAsync(db, """
            UPDATE templates.template_versions SET status = 'published', published_at = now(),
                   name = (SELECT t.name FROM templates.templates t WHERE t.id = template_id)
            WHERE id = $1
            """, version);
        await Admin.ExecAsync(db, "UPDATE templates.templates SET current_published_version_id = $2, status = 'published' WHERE id = $1", template, version);
    }

    public static async Task<Guid> SeedFieldAsync(IDatabaseEndpoints db, Guid workspace, Guid version, string fieldKey, int position)
    {
        var id = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO templates.template_fields (id, workspace_id, template_version_id, field_key, label, help_text, type, is_required, position, config, created_at)
            VALUES ($1, $2, $3, $4, 'Synthetic label', NULL, 'short_text', true, $5, $6::jsonb, now())
            """, id, workspace, version, fieldKey, position, ShortTextConfig);
        return id;
    }
}
