using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// Column-grant alignment for EF writes: a column the control role may not insert is never part of an EF INSERT (it
/// takes its database default), and no column is read back after a write (no RETURNING, which would need SELECT). The
/// physical defaults stay in the model for migrations; only EF's runtime save behaviour changes.
/// </summary>
internal static class WriteRestrictions
{
    /// <summary>Never inserted or updated by change tracking (only <c>ExecuteUpdate</c> writes it, when granted).</summary>
    public static PropertyBuilder<T> NotWrittenByTracking<T>(this PropertyBuilder<T> property)
    {
        property.ValueGeneratedNever();
        property.Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        property.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        return property;
    }

    /// <summary>Always written explicitly on insert, never generated or read back, despite its database default.</summary>
    public static PropertyBuilder<T> AlwaysInserted<T>(this PropertyBuilder<T> property)
    {
        property.ValueGeneratedNever();
        return property;
    }
}
