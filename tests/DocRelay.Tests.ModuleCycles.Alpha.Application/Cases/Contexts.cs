namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M23: a context of a module overrides none of the four forms of SaveChanges.

    namespace OverridesEverySave
    {
        internal sealed class Context(DbContextOptions options) : ModuleDbContext(options)
        {
            public override string Schema => "alpha";

            public override int SaveChanges() => base.SaveChanges();

            public override int SaveChanges(bool acceptAllChangesOnSuccess) => base.SaveChanges(acceptAllChangesOnSuccess);

            public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => base.SaveChangesAsync(cancellationToken);

            public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }

    namespace OverridesASaveInAnOwnBase
    {
        internal abstract class Base(DbContextOptions options) : ModuleDbContext(options)
        {
            public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        internal sealed class Context(DbContextOptions options) : Base(options)
        {
            public override string Schema => "alpha";
        }
    }
}
