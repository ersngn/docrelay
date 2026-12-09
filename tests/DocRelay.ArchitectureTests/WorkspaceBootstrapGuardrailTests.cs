using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// W01 guardrails (ADR-015 §10.38 and Amendment A9; owner decision D-21; design §5 invariants I-4…I-7). IL-based, so aliases,
/// method groups and lambdas cannot hide a call.
/// </summary>
public sealed class WorkspaceBootstrapGuardrailTests
{
    private static readonly List<System.Reflection.Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    private static List<string> Callers(string declaringType, string method) =>
        Assemblies.SelectMany(IlCalls.CallSites)
            .Where(c => c.Callee.DeclaringType?.FullName == declaringType && c.Callee.Name == method)
            .Select(static c => c.Owner).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>§10.38: only the workspace bootstrap authorizer may produce <c>AllowWorkspaceBootstrap</c> (I-5).</summary>
    [Fact]
    public void Only_the_bootstrap_authorizer_produces_a_bootstrap_decision() =>
        Assert.Equal(["DocRelay.Workspaces.Application.Bootstrap.WorkspaceBootstrapAuthorizer.AuthorizeAsync"],
            Callers(typeof(AuthorizationDecision).FullName!, nameof(AuthorizationDecision.AllowWorkspaceBootstrap)));

    /// <summary>I-6: the bootstrap outcome (mode, reservation, lease token) is written only by the authorizer.</summary>
    [Fact]
    public void Only_the_bootstrap_authorizer_records_the_bootstrap_state() =>
        Assert.Equal(["DocRelay.Workspaces.Application.Bootstrap.WorkspaceBootstrapAuthorizer.AuthorizeAsync"],
            Callers("DocRelay.Workspaces.Application.Bootstrap.WorkspaceBootstrapState", "Record"));

    /// <summary>D-21: exactly one request type is a bootstrap request, and it is not a generic idempotent command.</summary>
    [Fact]
    public void Only_CreateWorkspace_is_a_workspace_bootstrap_request()
    {
        var bootstrap = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(static t => typeof(IWorkspaceBootstrapRequest).IsAssignableFrom(t) && !t.IsInterface)
            .Select(static t => t.FullName!).ToList();
        Assert.Equal(["DocRelay.Workspaces.Application.Bootstrap.CreateWorkspaceCommand"], bootstrap);
        Assert.False(typeof(IIdempotentCommand).IsAssignableFrom(typeof(DocRelay.Workspaces.Application.Bootstrap.CreateWorkspaceCommand)));
    }

    /// <summary>D-21 / ADR-014 A1: the fixed behavior order is unchanged; W01 adds no pipeline behavior.</summary>
    [Fact]
    public void The_pipeline_order_is_unchanged()
    {
        var services = new ServiceCollection();
        services.AddDocRelayCqrs();
        var behaviors = services.Where(static d => d.ServiceType == typeof(IPipelineBehavior<,>))
            .Select(static d => d.ImplementationType!.Name).ToList();
        Assert.Equal(["AuthorizationBehavior`2", "ValidationBehavior`2", "TransactionBehavior`2", "IdempotencyBehavior`2"], behaviors);
    }

    /// <summary>I-7: registry rows and memberships are inserted only by the Workspaces store, only for the bootstrap use case.</summary>
    [Fact]
    public void Only_the_bootstrap_use_case_inserts_registry_rows_and_memberships()
    {
        var writers = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.DeclaringType is { IsGenericType: true } t
                && t.GetGenericTypeDefinition() == typeof(DbSet<>)
                && (t.GetGenericArguments()[0] == typeof(WorkspaceRegistryRow) || t.GetGenericArguments()[0] == typeof(MembershipRow))
                && c.Callee.Name is "Add" or "AddAsync" or "AddRange" or "AddRangeAsync" or "Attach" or "Update")
            .Select(static c => c.OwnerType.FullName!).Distinct().ToList();
        Assert.Equal(["DocRelay.Workspaces.Infrastructure.Persistence.WorkspaceStore"], writers);
        Assert.Equal(["DocRelay.Workspaces.Application.Bootstrap.CreateWorkspaceHandler.CreateAsync"],
            Callers("DocRelay.Workspaces.Application.IWorkspaceStore", "InsertAsync"));
    }

    /// <summary>§10.38: the control-plane contexts map no tenant row (they can never read tenant data through EF).</summary>
    [Fact]
    public void Control_plane_contexts_map_no_tenant_row()
    {
        static DbContextOptions<T> Options<T>() where T : DbContext =>
            new DbContextOptionsBuilder<T>().UseNpgsql("Host=127.0.0.1;Port=1;Database=none").Options;

        using var workspace = new WorkspaceControlDbContext(Options<WorkspaceControlDbContext>());
        using var identity = new IdentityModuleDbContext(Options<IdentityModuleDbContext>());
        foreach (var context in new DbContext[] { workspace, identity })
        {
            Assert.DoesNotContain(context.Model.GetEntityTypes(), static e => typeof(ITenantRow).IsAssignableFrom(e.ClrType));
        }

        Assert.Equal(["CreationRequestRow", "DirectoryMembershipRow", "DirectoryWorkspaceRow"],
            workspace.Model.GetEntityTypes().Select(static e => e.ClrType.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>§10.36 / I-13 (ADR-015 §7): the Workspaces module references no Billing assembly, so W01 cannot provision a trial.</summary>
    [Fact]
    public void Workspaces_reference_no_billing_assembly()
    {
        var offenders = Assemblies.Where(static a => a.GetName().Name!.StartsWith("DocRelay.Workspaces.", StringComparison.Ordinal))
            .SelectMany(static a => a.GetReferencedAssemblies().Select(r => $"{a.GetName().Name} -> {r.Name}"))
            .Where(static r => r.Contains("-> DocRelay.Billing.", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(offenders);
    }
}
