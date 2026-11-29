using DocRelay.Api;

var builder = WebApplication.CreateBuilder(args);
ApiHost.ConfigureServices(builder);

var app = ApiHost.Build(builder, ApiModuleCatalog.Endpoints);
await app.RunAsync();
