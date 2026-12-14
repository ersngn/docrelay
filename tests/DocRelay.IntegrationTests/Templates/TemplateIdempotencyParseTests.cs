using System.Collections.Concurrent;
using System.Data;
using System.Net;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Database;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// IDM-9, the parse and connection parts (ADR-021 decision 9; T02 §21.7; code review M-3): <c>ParseList</c> runs twice for a
/// fresh <c>createTemplate</c> (validator, handler) and once for a replay (validator only), and the validator's parse, which
/// the slot fill follows synchronously (no await in between), runs with no tenant unit of work active and the request's
/// Templates connection closed. A counting decorator over the codec records each call's context.
/// </summary>
public sealed class TemplateIdempotencyParseTests(PostgresFixture fixture) : IAsyncLifetime
{
    private TemplateTestKit kit = null!;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplateIdempotencyParseTests),
        afterComposition: static services =>
        {
            var inner = services.Single(static d => d.ServiceType == typeof(IRequirementFieldCodec));
            services.Remove(inner);
            services.AddSingleton<CountingCodec>(sp => new CountingCodec(
                (IRequirementFieldCodec)(inner.ImplementationInstance ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!)),
                sp.GetRequiredService<IHttpContextAccessor>()));
            services.AddSingleton<IRequirementFieldCodec>(static sp => sp.GetRequiredService<CountingCodec>());
        });

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    private CountingCodec Codec => kit.Host.Services.GetRequiredService<CountingCodec>();

    [Fact]
    public async Task IDM_9_two_parses_fresh_one_on_replay_and_no_unit_of_work_or_connection_during_the_fill()
    {
        var key = NewKey();
        var body = CreateBody("T", null, Field("a", 0), Field("b", 1));
        Codec.Calls.Clear();
        using (var fresh = await kit.CreateAsync(kit.Owner.Browser, body, key))
        {
            Assert.Equal(HttpStatusCode.Created, fresh.StatusCode);
        }

        var calls = Codec.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal((false, ConnectionState.Closed), (calls[0].UnitOfWorkActive, calls[0].Connection)); // the validator: fill happens here
        Assert.True(calls[1].UnitOfWorkActive, "the handler's parse runs inside the unit of work");

        Codec.Calls.Clear();
        using (var replay = await kit.CreateAsync(kit.Owner.Browser, body, key))
        {
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        }

        calls = Codec.Calls.ToArray();
        Assert.Single(calls);
        Assert.Equal((false, ConnectionState.Closed), (calls[0].UnitOfWorkActive, calls[0].Connection));
    }

    internal sealed record ParseCall(bool UnitOfWorkActive, ConnectionState Connection);

    internal sealed class CountingCodec(IRequirementFieldCodec inner, IHttpContextAccessor accessor) : IRequirementFieldCodec
    {
        public ConcurrentQueue<ParseCall> Calls { get; } = new();

        public RequirementFieldListOutcome ParseList(ReadOnlyMemory<byte> utf8FieldsArrayJson, string pathPrefix, int maxProblems)
        {
            var services = accessor.HttpContext?.RequestServices;
            var unitOfWork = services?.GetService<ITenantUnitOfWork>();
            var db = services?.GetService<TemplatesDbContext>();
            Calls.Enqueue(new ParseCall(unitOfWork?.IsActive ?? false, db?.Database.GetDbConnection().State ?? ConnectionState.Closed));
            return inner.ParseList(utf8FieldsArrayJson, pathPrefix, maxProblems);
        }

        public StoredRequirementConfigOutcome ReadStoredConfig(string typeWireValue, int configVersion, string configJson) =>
            inner.ReadStoredConfig(typeWireValue, configVersion, configJson);

        public StoredRequirementFieldOutcome ReadStoredField(StoredRequirementFieldColumns row) => inner.ReadStoredField(row);

        public StoredRequirementFieldListOutcome ReadStoredFieldList(string canonicalFieldsArrayJson, int configVersion) =>
            inner.ReadStoredFieldList(canonicalFieldsArrayJson, configVersion);
    }
}
