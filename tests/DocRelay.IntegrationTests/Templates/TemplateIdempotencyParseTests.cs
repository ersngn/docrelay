using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Database;
using DocRelay.Templates.Contracts.RequirementFields;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// IDM-9, the parse and connection parts (ADR-021 decision 9; T02 §21.7; code review M-3): <c>ParseList</c> runs twice for a
/// fresh <c>createTemplate</c> (validator, handler) and once for a replay (validator only), and the validator's parse, which
/// the slot fill follows synchronously (no await in between), runs with no tenant unit of work active (positive control: the
/// handler's parse runs inside it). Connection ownership (owner closeout, IDM-9): the unit of work opens its own connection
/// from the runtime data source, so a module context's connection proves nothing (delta review m-1). Instead the provider's
/// own instrumentation is read at the instant of each parse: Npgsql's <c>db.client.connection.count</c> (state "used") per
/// pool, polled synchronously through a <see cref="MeterListener"/>; no production abstraction. With no other request in
/// flight, the runtime pool has no connection in use during the validator's parse (and so during the fill that follows it
/// synchronously), and at least one during the handler's parse (positive control). The validator's only dependency is the
/// codec (no data access).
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
    public async Task IDM_9_two_parses_fresh_one_on_replay_and_no_unit_of_work_during_the_fill()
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
        Assert.False(calls[0].UnitOfWorkActive, "the validator's parse (the fill follows it) ran inside a unit of work");
        Assert.True(calls[1].UnitOfWorkActive, "positive control: the handler's parse runs inside the unit of work");

        // The runtime pool: this test's own database's pool whose connection the handler's unit of work holds (positive control:
        // at least one in use). Npgsql's metrics are process-wide, so pools of tests running in parallel against their own
        // isolated databases are excluded by the database name (CI 49526048189: a parallel test's runtime pool was in use).
        var database = $"Database={kit.Db.Name}";
        var runtime = calls[1].UsedByPool.Where(p => p.Value > 0 && p.Key.Contains("docrelay_app", StringComparison.Ordinal)
            && p.Key.Split(';').Any(part => string.Equals(part.Trim(), database, StringComparison.OrdinalIgnoreCase))).Select(static p => p.Key).ToList();
        Assert.True(runtime.Count >= 1, "positive control: no runtime-pool connection in use during the handler's parse; pools: "
            + string.Join("; ", calls[1].UsedByPool.Select(static p => $"{Redact(p.Key)}={p.Value}")));
        Assert.All(runtime, pool => Assert.Equal(0, calls[0].UsedByPool.GetValueOrDefault(pool)));
        Assert.Equal([typeof(IRequirementFieldCodec)], typeof(DocRelay.Templates.Infrastructure.Validation.CreateTemplateCommandValidator)
            .GetConstructors().Single().GetParameters().Select(static p => p.ParameterType).ToArray());

        Codec.Calls.Clear();
        using (var replay = await kit.CreateAsync(kit.Owner.Browser, body, key))
        {
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        }

        calls = Codec.Calls.ToArray();
        Assert.Single(calls);
        Assert.False(calls[0].UnitOfWorkActive);
        Assert.All(runtime, pool => Assert.Equal(0, calls[0].UsedByPool.GetValueOrDefault(pool)));
    }

    /// <summary>The pool name without credentials (Npgsql's default pool name is the connection string without the password).</summary>
    private static string Redact(string pool) => System.Text.RegularExpressions.Regex.Replace(pool, "(?i)(password|pwd)=[^;]*", "$1=***");

    internal sealed record ParseCall(bool UnitOfWorkActive, IReadOnlyDictionary<string, long> UsedByPool);

    internal sealed class CountingCodec(IRequirementFieldCodec inner, IHttpContextAccessor accessor) : IRequirementFieldCodec, IDisposable
    {
        private readonly NpgsqlPools _pools = new();

        public ConcurrentQueue<ParseCall> Calls { get; } = new();

        public RequirementFieldListOutcome ParseList(ReadOnlyMemory<byte> utf8FieldsArrayJson, string pathPrefix, int maxProblems)
        {
            var unitOfWork = accessor.HttpContext?.RequestServices.GetService<ITenantUnitOfWork>();
            Calls.Enqueue(new ParseCall(unitOfWork?.IsActive ?? false, _pools.UsedNow()));
            return inner.ParseList(utf8FieldsArrayJson, pathPrefix, maxProblems);
        }

        public void Dispose() => _pools.Dispose();

        public StoredRequirementConfigOutcome ReadStoredConfig(string typeWireValue, int configVersion, string configJson) =>
            inner.ReadStoredConfig(typeWireValue, configVersion, configJson);

        public StoredRequirementFieldOutcome ReadStoredField(StoredRequirementFieldColumns row) => inner.ReadStoredField(row);

        public StoredRequirementFieldListOutcome ReadStoredFieldList(string canonicalFieldsArrayJson, int configVersion) =>
            inner.ReadStoredFieldList(canonicalFieldsArrayJson, configVersion);
    }

    /// <summary>Npgsql's own pool metrics, polled on demand (observable instruments report on the calling thread).</summary>
    internal sealed class NpgsqlPools : IDisposable
    {
        [ThreadStatic]
        private static Dictionary<string, long>? t_used;

        private readonly MeterListener _listener = new();

        public NpgsqlPools()
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Npgsql" && instrument.Name == "db.client.connection.count")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<int>(static (_, value, tags, _) => Record(value, tags));
            _listener.SetMeasurementEventCallback<long>(static (_, value, tags, _) => Record(value, tags));
            _listener.Start();
        }

        private static void Record(long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? pool = null;
            string? state = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "db.client.connection.pool.name")
                {
                    pool = tag.Value?.ToString();
                }
                else if (tag.Key == "db.client.connection.state")
                {
                    state = tag.Value?.ToString();
                }
            }

            if (pool is not null && state == "used" && t_used is { } used)
            {
                used[pool] = used.GetValueOrDefault(pool) + value;
            }
        }

        public IReadOnlyDictionary<string, long> UsedNow()
        {
            t_used = new Dictionary<string, long>(StringComparer.Ordinal);
            _listener.RecordObservableInstruments();
            var result = t_used;
            t_used = null;
            return result;
        }

        public void Dispose() => _listener.Dispose();
    }
}
