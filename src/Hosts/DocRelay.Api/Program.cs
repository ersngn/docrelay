using DocRelay.Api;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

foreach (var module in ApiModuleCatalog.Modules)
{
    module.AddServices(builder.Services, builder.Configuration);
}

builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseExceptionHandler();

// Private API responses must never be cached, including errors (API Implementation Guide §1).
app.Use(static (context, next) =>
{
    context.Response.OnStarting(static state =>
    {
        ((HttpContext)state).Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    }, context);
    return next(context);
});

var api = app.MapGroup("/api/v1");
foreach (var endpoints in ApiModuleCatalog.Endpoints)
{
    endpoints.MapEndpoints(api);
}

// Liveness has no dependency checks (SAD §14). Readiness (DB, migrations) arrives with F02.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = static _ => false });

await app.RunAsync();
