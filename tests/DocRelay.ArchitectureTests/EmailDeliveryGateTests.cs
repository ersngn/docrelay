using System.Reflection;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// I01-T04 programming contract (ADR-015 Amendment A7; design note §11, matrix G1): the email port carries no transport,
/// Identity, workspace or billing type; MailKit and MimeKit are referenced by BuildingBlocks.Infrastructure only; the
/// relay never begins a transaction and its data source offers none; only the Worker registers the relay.
/// </summary>
public sealed class EmailDeliveryGateTests
{
    private const string DeliveryNamespace = "DocRelay.Identity.Infrastructure.Outbound.Delivery";
    private static readonly Type[] Port = [typeof(IEmailSender), typeof(EmailMessage), typeof(SendOutcome), typeof(EmailSendStatus)];
    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    [Fact]
    public void The_email_port_exposes_only_its_own_and_base_library_types()
    {
        var exposed = Port.SelectMany(static t => t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .SelectMany(static m => m switch
            {
                MethodInfo method => method.GetParameters().Select(static p => p.ParameterType).Append(method.ReturnType),
                PropertyInfo property => [property.PropertyType],
                FieldInfo field => [field.FieldType],
                ConstructorInfo constructor => constructor.GetParameters().Select(static p => p.ParameterType),
                _ => [],
            })
            .SelectMany(Flatten)
            .Distinct()
            .Where(static t => !Port.Contains(t) && t.Assembly != typeof(object).Assembly && t.Namespace?.StartsWith("System", StringComparison.Ordinal) != true)
            .Select(static t => t.FullName)
            .ToList();

        Assert.Empty(exposed);
    }

    [Fact]
    public void Only_building_blocks_infrastructure_references_mailkit_or_mimekit()
    {
        var root = ProjectGraph.FindRepositoryRoot();
        var declaring = ProjectGraph.LoadSourceProjects(root)
            .Where(static p => p.PackageReferences.Any(static r => r.StartsWith("MailKit", StringComparison.Ordinal) || r.StartsWith("MimeKit", StringComparison.Ordinal)))
            .Select(static p => p.Name)
            .ToList();
        Assert.Equal(["DocRelay.BuildingBlocks.Infrastructure"], declaring);

        var compiled = Assemblies
            .Where(static a => a.GetReferencedAssemblies().Any(static r => r.Name is "MailKit" or "MimeKit"))
            .Select(static a => a.GetName().Name)
            .ToList();
        Assert.Equal(["DocRelay.BuildingBlocks.Infrastructure"], compiled);
    }

    [Fact]
    public void The_relay_never_begins_a_transaction_and_the_mailer_data_source_offers_none()
    {
        var begins = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.OwnerType.Namespace == DeliveryNamespace || c.OwnerType == typeof(MailerDataSource))
            .Where(static c => c.Callee.Name.StartsWith("BeginTransaction", StringComparison.Ordinal)
                               || c.Callee.Name.Contains("ExecuteIn", StringComparison.Ordinal))
            .Select(static c => c.Owner)
            .ToList();
        Assert.Empty(begins);

        var surface = typeof(MailerDataSource).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(static m => m is MethodInfo { IsSpecialName: false })
            .Select(static m => m.Name)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(["Create", "Dispose", "DisposeAsync", "OpenConnectionAsync"], surface);
    }

    [Fact]
    public void Only_the_worker_host_registers_the_identity_email_relay()
    {
        var callers = Assemblies.SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.Name == "AddIdentityEmailRelay" && c.Callee.DeclaringType?.Namespace == DeliveryNamespace)
            .Select(static c => c.OwnerType.Assembly.GetName().Name)
            .Distinct()
            .ToList();

        Assert.Equal(["DocRelay.Worker"], callers);
        Assert.Empty(IlCalls.Unresolved);
    }

    private static IEnumerable<Type> Flatten(Type type) =>
        type.IsGenericType ? type.GetGenericArguments().SelectMany(Flatten).Append(type.GetGenericTypeDefinition())
        : type.HasElementType ? Flatten(type.GetElementType()!)
        : [type];
}
