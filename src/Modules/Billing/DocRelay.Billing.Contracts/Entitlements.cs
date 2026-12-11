namespace DocRelay.Billing.Contracts;

/// <summary>
/// The plan entitlement of the current workspace for one plan-gated operation (ADR-015 §7). The default value is None,
/// so an uninitialized or unknown decision never permits anything: callers proceed only on Granted.
/// </summary>
public enum EntitlementDecision
{
    /// <summary>Not entitled. The plan-gated command answers 409 PLAN_RESTRICTED and changes nothing.</summary>
    None = 0,

    /// <summary>Entitled. Only B01's provider (or a test double) ever returns it.</summary>
    Granted = 1,
}

/// <summary>
/// One plan-gated operation (ADR-015 §7: the API Specification lists QUOTA_EXCEEDED or PLAN_RESTRICTED for it). The set is
/// closed: no other value can be created, so there is no unknown dimension. <see cref="OperationName"/> is the operation's
/// name as headed in API_Specification.md (PascalCase); its openapi.yaml operationId is the same name in camelCase. Both
/// are drift-tested (ENT-00 ARCH-E4); this is not a second inventory.
/// </summary>
public sealed class EntitlementDimension
{
    private EntitlementDimension(string operationName) => OperationName = operationName;

    public string OperationName { get; }

    // The instances are declared before All: static initializers run in textual order (ARCH-E4 would catch a null).
    public static EntitlementDimension InviteMember { get; } = new("InviteMember");

    public static EntitlementDimension AcceptInvitation { get; } = new("AcceptInvitation");

    public static EntitlementDimension CreateCollectionDraft { get; } = new("CreateCollectionDraft");

    public static EntitlementDimension SendCollection { get; } = new("SendCollection");

    public static EntitlementDimension ReopenCollection { get; } = new("ReopenCollection");

    public static EntitlementDimension CreateBatch { get; } = new("CreateBatch");

    public static EntitlementDimension RetryBatchItems { get; } = new("RetryBatchItems");

    public static EntitlementDimension InitializeUpload { get; } = new("InitializeUpload");

    public static EntitlementDimension CreateCheckout { get; } = new("CreateCheckout");

    public static IReadOnlyList<EntitlementDimension> All { get; } =
    [
        InviteMember, AcceptInvitation, CreateCollectionDraft, SendCollection, ReopenCollection,
        CreateBatch, RetryBatchItems, InitializeUpload, CreateCheckout,
    ];

    public override string ToString() => OperationName;
}

/// <summary>
/// Plan entitlement of the <b>current authorized workspace</b> (the entered workspace scope; the workspace is never a
/// parameter), evaluated <b>inside the plan-gated command's tenant unit of work</b>. Implementation contract (every
/// implementation passes <c>EntitlementQueryContractTests</c>):
/// <list type="bullet">
/// <item>Without an active tenant unit of work or an entered workspace it throws <b>before any data access</b>; it never opens
/// a transaction of its own.</item>
/// <item>It returns Granted only when the workspace is entitled to the operation, and None otherwise, including for a
/// dimension it does not configure.</item>
/// <item>An infrastructure failure throws; it is never reported as None or Granted.</item>
/// <item>The cancellation token is honoured.</item>
/// <item>No result is cached across requests.</item>
/// </list>
/// Callers: plan-gated command handling only, after every in-transaction authorization re-check and before any effect; never
/// an authorizer, a query, an endpoint or an idempotent replay (ENT-00 ARCH-E3).
/// </summary>
public interface IEntitlementQuery
{
    Task<EntitlementDecision> CheckAsync(EntitlementDimension dimension, CancellationToken cancellationToken);
}
