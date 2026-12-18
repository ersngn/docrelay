using System.Collections.Concurrent;
using System.Text;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using DocRelay.Templates.Application.Templates;
using DocRelay.Templates.Domain.Templates;
using DocRelay.Templates.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>Where a <see cref="TemplateProbe"/> hook runs.</summary>
internal enum ProbePoint
{
    /// <summary>After the size statement returned (inside its unit of work), before the measure is used.</summary>
    AfterMeasure,

    /// <summary>Before the conditioned load is issued (the reservation already covers the verified measure).</summary>
    BeforeLoad,

    /// <summary>Inside the preliminary membership lookup's query (the coalescer's runner).</summary>
    Lookup,

    /// <summary>Before a store write step (insert, replace, update, touch); the id is the template or version id.</summary>
    BeforeWrite,

    /// <summary>T03 (PUB-10): immediately before the template row lock (RS-40) inside a handler; the id is the template id.</summary>
    BeforeTemplateLock,

    /// <summary>T03 (DUP-6): immediately after duplicate's conditioned source load returned; the id is the version id.</summary>
    AfterSourceLoad,
}

/// <summary>
/// One conditioned load as the probe saw it: what was materialized and what the reservation held at that moment.
/// <paramref name="RowBytes"/> is counted by a data-reader decorator at every row the statement returned (UTF-8 bytes of every
/// text value read, design §21.7), independently of the size formula; <paramref name="MaterializedSize"/> is the size formula
/// over the loaded fields. Covered: the reservation covers R(size), and the bytes actually read stay within the measured size
/// plus one description (at most 2000 characters, read once; ReadC's constant covers it).
/// </summary>
internal sealed record Materialization(Guid VersionId, long Counter, long MaterializedSize, long ReservationBytes, long RequiredReservation, bool ZeroRows,
    long RowBytes = 0, int Rows = 0)
{
    public const long DescriptionAllowance = 2000 * 4;

    public bool Covered => ZeroRows || (RequiredReservation <= ReservationBytes && RowBytes <= MaterializedSize + DescriptionAllowance);
}

/// <summary>
/// Test-only instrumentation of T02 (design §21.7 "materialization probe"; never production code): a decorator of the
/// Templates store, a decorator of the lookup coalescer's query and a gate observer, installed through DI after the
/// production composition. Hooks park a request deterministically (a <see cref="TaskCompletionSource"/>, never a sleep).
/// The probe computes the emitted size of every materialized row with the size statement's own formula and records whether
/// the request's reservation covered it at that instant.
/// </summary>
internal sealed class TemplateProbe : IAdmissionGateObserver
{
    private readonly ConcurrentQueue<Materialization> _materializations = new();
    private readonly ConcurrentDictionary<ProbePoint, Func<Guid, CancellationToken, Task>> _hooks = new();
    private readonly object _gate = new();
    private long _maxBytes;
    private int _maxSlots;
    private int _maxMetadataSlots;
    private int _measures;
    private int _lookups;

    public IReadOnlyList<Materialization> Materializations => [.. _materializations];

    public int Measures => Volatile.Read(ref _measures);

    /// <summary>Underlying lookup queries started (the coalescer's runner calls).</summary>
    public int Lookups => Volatile.Read(ref _lookups);

    public long MaxBytes { get { lock (_gate) { return _maxBytes; } } }

    public int MaxSlots { get { lock (_gate) { return _maxSlots; } } }

    public int MaxMetadataSlots { get { lock (_gate) { return _maxMetadataSlots; } } }

    public AdmissionPoolSnapshot? Last { get; private set; }

    /// <summary>Called for every observed gate state (under the gate lock): extra invariant checks may be added by a test.</summary>
    public Action<AdmissionPoolSnapshot>? OnChanged { get; set; }

    /// <summary>RBK-1: a write step (store method name) for which the store throws instead of writing.</summary>
    public Func<string, bool>? FailAt { get; set; }

    /// <summary>CO-4b: <see cref="System.Diagnostics.Stopwatch"/> timestamps at which an underlying lookup (the provider) completed.</summary>
    public ConcurrentQueue<long> LookupCompletions { get; } = new();

    /// <summary>CO-4b: exception types an underlying lookup ended with (type/inner/inner-inner).</summary>
    public ConcurrentQueue<string> LookupErrors { get; } = new();

    /// <summary>Exception types the size statement threw (N-1: a cancellation is not a statement timeout).</summary>
    public ConcurrentQueue<string> MeasureErrors { get; } = new();

    /// <summary>Write steps reached, by store method name, in order.</summary>
    public ConcurrentQueue<string> Steps { get; } = new();

    /// <summary>Lookup outcome override for the lookup query (after the hook): null keeps the real query's result.</summary>
    public Func<Guid, MembershipLookupResult?>? LookupOverride { get; set; }

    public static TemplateProbe Install(IServiceCollection services)
    {
        var probe = new TemplateProbe();
        services.AddSingleton(probe);
        services.AddSingleton<IAdmissionGateObserver>(probe);

        var store = services.Single(static d => d.ServiceType == typeof(ITemplateStore));
        services.Remove(store);
        services.AddScoped<ITemplateStore>(sp => new ProbeStore(
            (ITemplateStore)ActivatorUtilities.CreateInstance(sp, store.ImplementationType!), probe,
            sp.GetRequiredService<IAdmissionContext>(), sp.GetRequiredService<TemplateAdmissionOptions>()));

        services.ConfigureDbContext<TemplatesDbContext>(static (_, o) => o.AddInterceptors(new RowCountingInterceptor()));

        services.Replace(ServiceDescriptor.Singleton<IMembershipLookupCoalescer>(sp =>
            new ProbeCoalescer(sp.GetRequiredService<MembershipLookupCoalescer>(), probe)));
        return probe;
    }

    /// <summary>Runs <paramref name="hook"/> at <paramref name="point"/> for every call until removed.</summary>
    public void On(ProbePoint point, Func<Guid, CancellationToken, Task> hook) => _hooks[point] = hook;

    public void Off(ProbePoint point) => _hooks.TryRemove(point, out _);

    /// <summary>Parks the first <paramref name="count"/> calls at <paramref name="point"/> until <see cref="Parked.Release"/>.</summary>
    public Parked Park(ProbePoint point, int count = 1, Func<Guid, bool>? when = null)
    {
        var parked = new Parked(count);
        On(point, async (id, ct) =>
        {
            if ((when?.Invoke(id) ?? true) && parked.TryEnter())
            {
                await parked.WaitAsync(ct).ConfigureAwait(false);
            }
        });
        return parked;
    }

    public void Changed(string pool, AdmissionPoolSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            _maxBytes = Math.Max(_maxBytes, snapshot.Bytes);
            _maxSlots = Math.Max(_maxSlots, snapshot.Slots);
            _maxMetadataSlots = Math.Max(_maxMetadataSlots, snapshot.MetadataSlots);
            Last = snapshot;
        }

        OnChanged?.Invoke(snapshot);
    }

    internal Task RunAsync(ProbePoint point, Guid id, CancellationToken ct) =>
        _hooks.TryGetValue(point, out var hook) ? hook(id, ct) : Task.CompletedTask;

    internal async Task WriteAsync(string step, Guid id, CancellationToken ct)
    {
        Steps.Enqueue(step);
        await RunAsync(ProbePoint.BeforeWrite, id, ct).ConfigureAwait(false);
        if (FailAt?.Invoke(step) == true)
        {
            throw new InvalidOperationException("Injected store fault (test probe).");
        }
    }

    internal void Measured() => Interlocked.Increment(ref _measures);

    internal void LookupStarted() => Interlocked.Increment(ref _lookups);

    internal void Record(Materialization m) => _materializations.Enqueue(m);

    /// <summary>The size statement's formula (design §22.14) over materialized rows.</summary>
    public static long EmittedSize(LoadedTemplateVersion loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        return loaded.Fields.Sum(static f => (long)Encoding.UTF8.GetByteCount(f.ConfigJson) + Encoding.UTF8.GetByteCount(f.FieldKey)
            + Encoding.UTF8.GetByteCount(f.Label) + Encoding.UTF8.GetByteCount(f.HelpText ?? "") + Encoding.UTF8.GetByteCount(f.TypeWireValue) + 64);
    }

    internal sealed class Parked(int count)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        // Bounded: a request that never reaches the parked point (it finished early or failed differently) fails the test
        // with a TimeoutException instead of hanging it until the runner's own timeout.
        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public int Entered => Volatile.Read(ref _entered);

        public bool TryEnter()
        {
            var n = Interlocked.Increment(ref _entered);
            if (n > count)
            {
                return false;
            }

            if (n == count)
            {
                _reached.TrySetResult();
            }

            return true;
        }

        public Task WaitAsync(CancellationToken ct) => _release.Task.WaitAsync(ct);

        public void Release() => _release.TrySetResult();
    }

    private sealed class ProbeStore(ITemplateStore inner, TemplateProbe probe, IAdmissionContext admission, TemplateAdmissionOptions options) : ITemplateStore
    {
        public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) => inner.NowAsync(cancellationToken);

        public async Task<Template?> LockTemplateAsync(Guid templateId, CancellationToken cancellationToken)
        {
            await probe.RunAsync(ProbePoint.BeforeTemplateLock, templateId, cancellationToken).ConfigureAwait(false);
            return await inner.LockTemplateAsync(templateId, cancellationToken).ConfigureAwait(false);
        }

        public Task<TemplateRevision?> LockDraftAsync(Guid templateId, CancellationToken cancellationToken) => inner.LockDraftAsync(templateId, cancellationToken);

        public Task<TemplateRevision?> FindDraftAsync(Guid templateId, CancellationToken cancellationToken) => inner.FindDraftAsync(templateId, cancellationToken);

        public Task<int> MaxRevisionAsync(Guid templateId, CancellationToken cancellationToken) => inner.MaxRevisionAsync(templateId, cancellationToken);

        public async Task InsertTemplateAsync(Template template, TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(InsertTemplateAsync), template.Id, cancellationToken).ConfigureAwait(false);
            await inner.InsertTemplateAsync(template, draft, fields, cancellationToken).ConfigureAwait(false);
        }

        public async Task<DraftInsertResult> InsertDraftAsync(TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(InsertDraftAsync), draft.TemplateId, cancellationToken).ConfigureAwait(false);
            return await inner.InsertDraftAsync(draft, fields, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> ReplaceFieldsAsync(TemplateRevision draft, IReadOnlyList<NewTemplateField> fields, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(ReplaceFieldsAsync), draft.TemplateId, cancellationToken).ConfigureAwait(false);
            return await inner.ReplaceFieldsAsync(draft, fields, now, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> UpdateTemplateAsync(Template current, Template next, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(UpdateTemplateAsync), current.Id, cancellationToken).ConfigureAwait(false);
            return await inner.UpdateTemplateAsync(current, next, cancellationToken).ConfigureAwait(false);
        }

        public async Task TouchTemplateAsync(Guid templateId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(TouchTemplateAsync), templateId, cancellationToken).ConfigureAwait(false);
            await inner.TouchTemplateAsync(templateId, now, cancellationToken).ConfigureAwait(false);
        }

        public async Task UpdateDraftDescriptionAsync(Guid draftId, string? description, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(UpdateDraftDescriptionAsync), draftId, cancellationToken).ConfigureAwait(false);
            await inner.UpdateDraftDescriptionAsync(draftId, description, cancellationToken).ConfigureAwait(false);
        }

        public Task<TemplateDetails?> FindTemplateAsync(Guid templateId, CancellationToken cancellationToken) => inner.FindTemplateAsync(templateId, cancellationToken);

        public Task<IReadOnlyList<TemplateDetails>> ListTemplatesAsync(TemplateListFilter filter, KeysetPosition? after, int take, CancellationToken cancellationToken) =>
            inner.ListTemplatesAsync(filter, after, take, cancellationToken);

        public async Task<VersionMeasure?> MeasureAsync(Guid templateId, VersionPurpose purpose, Guid? versionId, CancellationToken cancellationToken)
        {
            VersionMeasure? measure;
            try
            {
                measure = await inner.MeasureAsync(templateId, purpose, versionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                probe.MeasureErrors.Enqueue(error.GetType().Name);
                throw;
            }

            probe.Measured();
            await probe.RunAsync(ProbePoint.AfterMeasure, measure?.VersionId ?? Guid.Empty, cancellationToken).ConfigureAwait(false);
            return measure;
        }

        public async Task<LoadedTemplateVersion?> LoadIfCounterAsync(Guid templateId, Guid versionId, long counter, bool publishedOnly, CancellationToken cancellationToken)
        {
            await probe.RunAsync(ProbePoint.BeforeLoad, versionId, cancellationToken).ConfigureAwait(false);
            var tally = RowTally.Begin();
            var loaded = await inner.LoadIfCounterAsync(templateId, versionId, counter, publishedOnly, cancellationToken).ConfigureAwait(false);
            RowTally.End();
            var size = loaded is null ? 0 : EmittedSize(loaded);
            probe.Record(new Materialization(versionId, counter, size, admission.Current?.Bytes ?? 0, options.ReadReservation(size), loaded is null,
                tally.Bytes, tally.Rows));
            return loaded;
        }

        public Task<IReadOnlyList<VersionMeasure>> ListPublishedMeasuresAsync(Guid templateId, KeysetPosition? after, int take, CancellationToken cancellationToken) =>
            inner.ListPublishedMeasuresAsync(templateId, after, take, cancellationToken);

        public Task<bool> HasRequiredFieldAsync(Guid versionId, CancellationToken cancellationToken) => inner.HasRequiredFieldAsync(versionId, cancellationToken);

        public async Task<bool> PromoteDraftAsync(TemplateRevision draft, TemplateRevision promoted, string nameSnapshot, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(PromoteDraftAsync), draft.TemplateId, cancellationToken).ConfigureAwait(false);
            return await inner.PromoteDraftAsync(draft, promoted, nameSnapshot, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> UpdateTemplateStateAsync(Template current, Template next, CancellationToken cancellationToken)
        {
            await probe.WriteAsync(nameof(UpdateTemplateStateAsync), current.Id, cancellationToken).ConfigureAwait(false);
            return await inner.UpdateTemplateStateAsync(current, next, cancellationToken).ConfigureAwait(false);
        }

        public async Task<LoadedTemplateSource?> LoadSourceIfCounterAsync(Guid templateId, Guid versionId, long counter, CancellationToken cancellationToken)
        {
            await probe.RunAsync(ProbePoint.BeforeLoad, versionId, cancellationToken).ConfigureAwait(false);
            var tally = RowTally.Begin();
            var loaded = await inner.LoadSourceIfCounterAsync(templateId, versionId, counter, cancellationToken).ConfigureAwait(false);
            RowTally.End();
            await probe.RunAsync(ProbePoint.AfterSourceLoad, versionId, cancellationToken).ConfigureAwait(false);
            var size = loaded is null ? 0 : EmittedSize(loaded.Version);
            probe.Record(new Materialization(versionId, counter, size, admission.Current?.Bytes ?? 0, options.ReadReservation(size), loaded is null,
                tally.Bytes, tally.Rows));
            return loaded;
        }
    }

    private sealed class ProbeCoalescer(MembershipLookupCoalescer inner, TemplateProbe probe) : IMembershipLookupCoalescer
    {
        public ValueTask<AccountingKey> ResolveAsync(string principalKey, Guid workspaceId,
            Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> lookup, CancellationToken cancellationToken) =>
            inner.ResolveAsync(principalKey, workspaceId, async (services, ct) =>
            {
                probe.LookupStarted();
                try
                {
                    await probe.RunAsync(ProbePoint.Lookup, workspaceId, ct).ConfigureAwait(false);
                    var result = await lookup(services, ct).ConfigureAwait(false);
                    return probe.LookupOverride?.Invoke(workspaceId) ?? result;
                }
                catch (Exception error)
                {
                    probe.LookupErrors.Enqueue(error.GetType().Name + "/" + error.InnerException?.GetType().Name + "/" + (error.InnerException?.InnerException?.GetType().Name ?? ""));
                    throw;
                }
                finally
                {
                    probe.LookupCompletions.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp()); // CO-4b: the provider's actual completion
                }
            }, cancellationToken);
    }
}
