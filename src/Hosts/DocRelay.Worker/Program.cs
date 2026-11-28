using DocRelay.Worker;

using var host = WorkerHost.CreateBuilder(args).Build();
await host.RunAsync();
