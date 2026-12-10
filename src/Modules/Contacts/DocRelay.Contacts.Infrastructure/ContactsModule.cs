using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Contacts.Application.Contacts;
using DocRelay.Contacts.Infrastructure.Persistence;
using DocRelay.Contacts.Infrastructure.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Contacts.Infrastructure;

/// <summary>
/// Composition of the Contacts module (C01-T01): the tenant context, the store, the six use cases with one authorizer each
/// (the C01 permission matrix) and their validators. Workspace authority comes from the Workspaces.Contracts ports.
/// </summary>
public sealed class ContactsModule : IModule
{
    public string Name => "Contacts";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<ContactsDbContext>(ContactsDbContext.SchemaName);

        services.AddScoped<IContactStore, ContactStore>();
        services.AddScoped<ContactWriter>();

        services.AddQueryHandler<ListContactsQuery, Page<ContactDetails>, ListContactsHandler>();
        services.AddRequestAuthorizer<ListContactsQuery, ContactAuthorizer>();
        services.AddRequestValidator<ListContactsQuery, ListContactsQueryValidator>();

        services.AddQueryHandler<GetContactQuery, ContactDetails, GetContactHandler>();
        services.AddRequestAuthorizer<GetContactQuery, ContactAuthorizer>();

        services.AddCommandHandler<CreateContactCommand, ContactDetails, CreateContactHandler>();
        services.AddRequestAuthorizer<CreateContactCommand, ContactAuthorizer>();
        services.AddRequestValidator<CreateContactCommand, CreateContactCommandValidator>();

        services.AddCommandHandler<UpdateContactCommand, ContactDetails, UpdateContactHandler>();
        services.AddRequestAuthorizer<UpdateContactCommand, ContactAuthorizer>();
        services.AddRequestValidator<UpdateContactCommand, UpdateContactCommandValidator>();

        services.AddCommandHandler<ArchiveContactCommand, ContactDetails, ArchiveContactHandler>();
        services.AddRequestAuthorizer<ArchiveContactCommand, ContactAuthorizer>();

        services.AddCommandHandler<RestoreContactCommand, ContactDetails, RestoreContactHandler>();
        services.AddRequestAuthorizer<RestoreContactCommand, ContactAuthorizer>();
    }
}
