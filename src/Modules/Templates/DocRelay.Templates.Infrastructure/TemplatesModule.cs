using System.Globalization;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Templates.Application.Templates;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.Persistence;
using DocRelay.Templates.Infrastructure.RequirementFields;
using DocRelay.Templates.Infrastructure.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.Templates.Infrastructure;

/// <summary>
/// Composition of the Templates module (T02-T01): the codec (T01), the tenant context and store, the nine operations with
/// the T02 authorizer and validators, the version loader (VBM) and the admission policy. The policy's class defaults are
/// provisional test values; the approved development configuration is the API's <c>appsettings.Development.json</c> and no
/// production value is approved. FEAS-6 is checked here at startup.
/// </summary>
public sealed class TemplatesModule : IModule
{
    public string Name => "Templates";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<TemplatesDbContext>(TemplatesDbContext.SchemaName);
        services.AddSingleton<IRequirementFieldCodec, RequirementFieldCodec>();

        var admission = ReadAdmissionOptions(configuration.GetSection(TemplateAdmissionOptions.Section));
        admission.EnsureFeasible();
        services.AddSingleton(admission);
        services.AddSingleton(new AdmissionPoolDemand(TemplateAdmissionOptions.Pool, Name, admission.LargestReservationBytes));
        services.TryAddScoped<IAdmissionContext, AdmissionContext>();

        services.AddScoped<ITemplateStore, TemplateStore>();
        services.AddScoped<TemplateWriter>();
        services.AddScoped<TemplateVersionLoader>();
        services.AddScoped<TemplateAuthorizer>();

        services.AddQueryHandler<ListTemplatesQuery, Page<TemplateDetails>, ListTemplatesHandler>();
        services.AddRequestAuthorizer<ListTemplatesQuery, TemplateAuthorizer>();
        services.AddRequestValidator<ListTemplatesQuery, ListTemplatesQueryValidator>();

        services.AddQueryHandler<GetTemplateQuery, TemplateDetails, GetTemplateHandler>();
        services.AddRequestAuthorizer<GetTemplateQuery, TemplateAuthorizer>();

        services.AddCommandHandler<CreateTemplateCommand, TemplateDetails, CreateTemplateHandler>();
        services.AddRequestAuthorizer<CreateTemplateCommand, TemplateAuthorizer>();
        services.AddRequestValidator<CreateTemplateCommand, CreateTemplateCommandValidator>();

        services.AddCommandHandler<UpdateTemplateMetadataCommand, TemplateDetails, UpdateTemplateMetadataHandler>();
        services.AddRequestAuthorizer<UpdateTemplateMetadataCommand, TemplateAuthorizer>();
        services.AddRequestValidator<UpdateTemplateMetadataCommand, UpdateTemplateMetadataCommandValidator>();

        services.AddCommandHandler<ReplaceTemplateFieldsCommand, TemplateVersionDetails, ReplaceTemplateFieldsHandler>();
        services.AddRequestAuthorizer<ReplaceTemplateFieldsCommand, TemplateAuthorizer>();
        services.AddRequestValidator<ReplaceTemplateFieldsCommand, ReplaceTemplateFieldsCommandValidator>();

        services.AddCommandHandler<CreateTemplateDraftCommand, TemplateVersionDetails, CreateTemplateDraftHandler>();
        services.AddRequestAuthorizer<CreateTemplateDraftCommand, TemplateAuthorizer>();

        services.AddCommandHandler<PublishTemplateCommand, TemplateVersionDetails, PublishTemplateHandler>();
        services.AddRequestAuthorizer<PublishTemplateCommand, TemplateAuthorizer>();

        services.AddCommandHandler<ArchiveTemplateCommand, TemplateDetails, ArchiveTemplateHandler>();
        services.AddRequestAuthorizer<ArchiveTemplateCommand, TemplateAuthorizer>();

        services.AddCommandHandler<DuplicateTemplateCommand, TemplateDetails, DuplicateTemplateHandler>();
        services.AddRequestAuthorizer<DuplicateTemplateCommand, TemplateAuthorizer>();

        services.AddQueryHandler<MeasureTemplateVersionQuery, VersionMeasure, MeasureTemplateVersionHandler>();
        services.AddRequestAuthorizer<MeasureTemplateVersionQuery, TemplateAuthorizer>();

        services.AddQueryHandler<LoadTemplateVersionQuery, TemplateVersionDetails, LoadTemplateVersionHandler>();
        services.AddRequestAuthorizer<LoadTemplateVersionQuery, TemplateAuthorizer>();

        services.AddQueryHandler<ListTemplateVersionMeasuresQuery, Page<VersionMeasure>, ListTemplateVersionMeasuresHandler>();
        services.AddRequestAuthorizer<ListTemplateVersionMeasuresQuery, TemplateAuthorizer>();
    }

    /// <summary>The policy: provisional class defaults, overridden by configuration (development: option 2, T02-T01 §21).</summary>
    internal static TemplateAdmissionOptions ReadAdmissionOptions(IConfigurationSection section)
    {
        var o = new TemplateAdmissionOptions();
        double D(string key, double fallback) => section[key] is { } v ? double.Parse(v, CultureInfo.InvariantCulture) : fallback;
        long L(string key, long fallback) => section[key] is { } v ? long.Parse(v, CultureInfo.InvariantCulture) : fallback;
        TimeSpan T(string key, TimeSpan fallback) => section[key] is { } v ? TimeSpan.Parse(v, CultureInfo.InvariantCulture) : fallback;
        o.WriteK = D(nameof(o.WriteK), o.WriteK);
        o.WriteC = L(nameof(o.WriteC), o.WriteC);
        o.ReadK = D(nameof(o.ReadK), o.ReadK);
        o.ReadC = L(nameof(o.ReadC), o.ReadC);
        o.MaxReservationBytes = L(nameof(o.MaxReservationBytes), o.MaxReservationBytes);
        o.MaxVersionBytes = L(nameof(o.MaxVersionBytes), o.MaxVersionBytes);
        o.LoadAttempts = (int)L(nameof(o.LoadAttempts), o.LoadAttempts);
        o.ResponseDeadlineMax = T(nameof(o.ResponseDeadlineMax), o.ResponseDeadlineMax);
        o.PreHeaderDeadline = T(nameof(o.PreHeaderDeadline), o.PreHeaderDeadline);
        o.MinimumBytesPerSecond = L(nameof(o.MinimumBytesPerSecond), o.MinimumBytesPerSecond);
        o.DeadlineGrace = T(nameof(o.DeadlineGrace), o.DeadlineGrace);
        return o;
    }
}
