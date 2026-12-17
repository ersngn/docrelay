using DocRelay.BuildingBlocks.Application.Admission;
using Microsoft.Extensions.Options;

namespace DocRelay.BuildingBlocks.Infrastructure.Admission;

/// <summary>
/// One admission pool (design §10.3, §21.5 B, §22.4.2). The defaults below are the design's proposed shares and counts,
/// never approved production values; the only approved pool is the development configuration (T02-T01 option 2, the API's
/// <c>appsettings.Development.json</c>). Byte
/// values are absolute; the illustrative shares (P 20 %, W 40 %, U 40 % of M) are applied by configuration.
/// </summary>
public sealed class AdmissionPoolOptions
{
    /// <summary>M: the pool's byte budget.</summary>
    public long BudgetBytes { get; set; }

    /// <summary>R_top: the largest legitimate reservation of any route in the pool (feasibility input).</summary>
    public long LargestReservationBytes { get; set; }

    /// <summary>P_cap: a principal's bytes across both accounting categories.</summary>
    public long PrincipalBytes { get; set; }

    /// <summary>P_u: a principal's bytes inside the unattributed category U.</summary>
    public long PrincipalUnattributedBytes { get; set; }

    /// <summary>W_cap: bytes charged to one verified workspace.</summary>
    public long WorkspaceBytes { get; set; }

    /// <summary>U_cap: bytes charged to U in total.</summary>
    public long UnattributedBytes { get; set; }

    public long LargeReservationThresholdBytes { get; set; } = 1024 * 1024;

    public int PrincipalLargeReservations { get; set; } = 2;

    public TimeSpan BoundedWait { get; set; } = TimeSpan.FromSeconds(2);

    public int AdmissionQueue { get; set; } = 32;

    public int PrincipalWaiters { get; set; } = 2;

    public int WorkspaceWaiters { get; set; } = 16;

    public int UnattributedWaiters { get; set; } = 8;

    public int PrincipalUnattributedWaiters { get; set; } = 1;

    public int Slots { get; set; } = 8;

    public int WorkspaceSlots { get; set; } = 4;

    public int UnattributedSlots { get; set; } = 2;

    /// <summary>Slot holders plus slot waiters per principal, across both categories (revision 6, M-1).</summary>
    public int PrincipalSlots { get; set; } = 2;

    public int PrincipalUnattributedSlots { get; set; } = 1;

    public int MetadataSlots { get; set; } = 5;

    public int WorkspaceMetadataSlots { get; set; } = 2;

    public int UnattributedMetadataSlots { get; set; } = 2;

    /// <summary>Metadata slots per principal across both categories (revision 9, N-1).</summary>
    public int PrincipalMetadataSlots { get; set; } = 1;

    public int SlotQueue { get; set; } = 32;

    public int WorkspaceSlotWaiters { get; set; } = 12;

    public int UnattributedSlotWaiters { get; set; } = 8;

    public int PrincipalUnattributedSlotWaiters { get; set; } = 1;

    public int MetadataWaiters { get; set; } = 16;

    public int WorkspaceMetadataWaiters { get; set; } = 8;

    public int UnattributedMetadataWaiters { get; set; } = 6;

    public int PrincipalMetadataWaiters { get; set; } = 1;
}

/// <summary>The preliminary lookup's bounds (design §22.5).</summary>
public sealed class LookupOptions
{
    public int Permits { get; set; } = 2;

    public int Queue { get; set; } = 32;

    public int LaneRunning { get; set; } = 1;

    public int LaneQueued { get; set; } = 8;

    public int PrincipalEntries { get; set; } = 2;

    public int JoinersPerEntry { get; set; } = 8;

    public int PrincipalJoiners { get; set; } = 16;

    /// <summary>J_max; FEAS-C4 requires at least JoinersPerEntry × (Permits + Queue).</summary>
    public int MaxJoiners { get; set; } = 272;

    public TimeSpan RequestWait { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan QueryTimeout { get; set; } = TimeSpan.FromSeconds(2);
}

/// <summary>Admission configuration: the pools, the lookup bounds and the heap feasibility inputs (FEAS-4).</summary>
public sealed class AdmissionOptions
{
    public const string Section = "Admission";

    public Dictionary<string, AdmissionPoolOptions> Pools { get; } = new(StringComparer.Ordinal);

    public LookupOptions Lookup { get; } = new();

    /// <summary>B: the measured baseline managed-heap bytes of the process under the other workloads.</summary>
    public long BaselineHeapBytes { get; set; }

    /// <summary>h: the headroom share of H − B (≥ 0.25 proposed).</summary>
    public double HeadroomShare { get; set; } = 0.25;
}

/// <summary>
/// Startup feasibility (design §21.5 A, §22.10; FEAS-1, -2, -4, -7, -8 and FEAS-C1 to C4): an infeasible configuration does
/// not start (fail closed). H is the runtime's GC available memory (R3: 75 % of the container limit by default).
/// </summary>
public sealed class AdmissionOptionsValidator(IEnumerable<AdmissionPoolDemand> demands, Func<long> availableHeapBytes) : IValidateOptions<AdmissionOptions>
{
    public AdmissionOptionsValidator(IEnumerable<AdmissionPoolDemand> demands)
        : this(demands, static () => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)
    {
    }

    public AdmissionOptionsValidator(Func<long> availableHeapBytes)
        : this([], availableHeapBytes)
    {
    }

    public ValidateOptionsResult Validate(string? name, AdmissionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        long budgets = 0;
        foreach (var (pool, p) in options.Pools)
        {
            budgets += p.BudgetBytes;
            ByteRules(pool, p, failures);
            SlotRules(pool, p, failures);
            MetadataRules(pool, p, failures);
            QueueRules(pool, p, failures);
        }

        foreach (var demand in demands)
        {
            // An unconfigured pool fails closed at the route (503); a configured one must admit the module's maximum.
            if (options.Pools.TryGetValue(demand.Pool, out var p))
            {
                Require(failures, demand.LargestReservationBytes <= p.LargestReservationBytes,
                    $"{demand.Pool}: FEAS-1 R_top >= the largest reservation of {demand.Module} ({demand.LargestReservationBytes} bytes)");
            }
        }

        LookupRules(options.Lookup, failures);
        var available = availableHeapBytes();
        Require(failures, options.HeadroomShare is >= 0 and < 1
            && budgets <= (available - options.BaselineHeapBytes) * (1 - options.HeadroomShare), "FEAS-4 sum of M <= (H - B) * (1 - h)");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Require(List<string> failures, bool condition, string rule)
    {
        if (!condition)
        {
            failures.Add(rule);
        }
    }

    private static void ByteRules(string pool, AdmissionPoolOptions p, List<string> f)
    {
        var r = p.LargestReservationBytes;
        Require(f, r > 0 && r <= p.PrincipalUnattributedBytes && p.PrincipalUnattributedBytes <= p.PrincipalBytes, $"{pool}: FEAS-1 R_top <= P_u <= P_cap");
        Require(f, p.PrincipalBytes <= p.WorkspaceBytes && p.WorkspaceBytes <= p.BudgetBytes, $"{pool}: FEAS-1 P_cap <= W_cap <= M");
        Require(f, p.WorkspaceBytes - p.PrincipalBytes >= r, $"{pool}: FEAS-2 W_cap - P_cap >= R_top");
        Require(f, p.WorkspaceBytes + p.UnattributedBytes + r <= p.BudgetBytes, $"{pool}: FEAS-7 W_cap + U_cap + R_top <= M");
        Require(f, p.UnattributedBytes - p.PrincipalUnattributedBytes >= r, $"{pool}: FEAS-8 U_cap - P_u >= R_top");
        Require(f, p.PrincipalLargeReservations >= 1 && p.BoundedWait > TimeSpan.Zero, $"{pool}: principal large reservations >= 1; bounded wait > 0");
    }

    private static void SlotRules(string pool, AdmissionPoolOptions p, List<string> f)
    {
        Require(f, p.WorkspaceSlots + p.UnattributedSlots + 1 <= p.Slots, $"{pool}: FEAS-C1 S_w + S_u + 1 <= S");
        Require(f, p.WorkspaceSlots - p.PrincipalSlots >= 1, $"{pool}: FEAS-C1 S_w - principal slots >= 1");
        Require(f, p.PrincipalUnattributedSlots >= 1 && p.UnattributedSlots - p.PrincipalUnattributedSlots >= 1, $"{pool}: FEAS-C1 S_u - principal U slots >= 1");
        Require(f, p.MetadataSlots <= p.Slots, $"{pool}: FEAS-C1 metadata sub-cap <= S");
    }

    private static void MetadataRules(string pool, AdmissionPoolOptions p, List<string> f)
    {
        Require(f, p.WorkspaceMetadataSlots + p.UnattributedMetadataSlots + 1 <= p.MetadataSlots, $"{pool}: FEAS-C2 workspace + U metadata + 1 <= sub-cap");
        Require(f, p.PrincipalMetadataSlots >= 1 && p.WorkspaceMetadataSlots - p.PrincipalMetadataSlots >= 1, $"{pool}: FEAS-C2 workspace metadata - principal metadata >= 1");
        Require(f, p.UnattributedMetadataSlots - p.PrincipalMetadataSlots >= 1, $"{pool}: FEAS-C2 U metadata - principal metadata >= 1");
        Require(f, p.WorkspaceMetadataSlots <= p.WorkspaceSlots && p.UnattributedMetadataSlots <= p.UnattributedSlots, $"{pool}: FEAS-C2 metadata subsets");
    }

    private static void QueueRules(string pool, AdmissionPoolOptions p, List<string> f)
    {
        Require(f, p.WorkspaceWaiters + p.UnattributedWaiters + 1 <= p.AdmissionQueue && p.WorkspaceWaiters - p.PrincipalWaiters >= 1, $"{pool}: FEAS-C3 admission queue");
        Require(f, p.PrincipalUnattributedWaiters >= 1 && p.UnattributedWaiters - p.PrincipalUnattributedWaiters >= 1, $"{pool}: FEAS-C3 U admission waiters");
        Require(f, p.WorkspaceSlotWaiters + p.UnattributedSlotWaiters + 1 <= p.SlotQueue && p.WorkspaceSlotWaiters - p.PrincipalSlots >= 1, $"{pool}: FEAS-C3 slot queue");
        Require(f, p.PrincipalUnattributedSlotWaiters >= 1 && p.UnattributedSlotWaiters - p.PrincipalUnattributedSlotWaiters >= 1, $"{pool}: FEAS-C3 U slot waiters");
        Require(f, p.WorkspaceMetadataWaiters + p.UnattributedMetadataWaiters + 1 <= p.MetadataWaiters && p.MetadataWaiters <= p.SlotQueue, $"{pool}: FEAS-C3 metadata waiters");
        Require(f, p.PrincipalMetadataWaiters >= 1 && p.WorkspaceMetadataWaiters - p.PrincipalMetadataWaiters >= 1
            && p.UnattributedMetadataWaiters - p.PrincipalMetadataWaiters >= 1, $"{pool}: FEAS-C3 metadata waiters per principal");
    }

    private static void LookupRules(LookupOptions l, List<string> f)
    {
        Require(f, l.LaneRunning >= 1 && l.LaneRunning + 1 <= l.Permits && l.LaneQueued + 1 <= l.Queue, "FEAS-C4 lookup lanes");
        Require(f, l.JoinersPerEntry >= 1 && l.PrincipalEntries >= 1 && l.PrincipalJoiners >= 1, "FEAS-C4 lookup minimums");
        Require(f, (long)l.MaxJoiners >= (long)l.JoinersPerEntry * (l.Permits + l.Queue), "FEAS-C4 J_max >= joiners per entry x (permits + queue)");
        Require(f, l.RequestWait > TimeSpan.Zero && l.QueryTimeout > TimeSpan.Zero, "FEAS-C4 lookup timeouts");
    }
}
