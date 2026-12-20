namespace DocRelay.Workspaces.Contracts;

/// <summary>
/// The billing profile of the entered workspace, as recorded at creation (B01 design §5.3, gap G-1): the declared billing
/// country (ISO 3166-1 alpha-2, upper case). It is declared, not verified (W01 never sets <c>country_verified_at</c>), so it
/// selects a trial region only and is never evidence for a paid activation (B03).
/// </summary>
public sealed record WorkspaceBillingProfile(string BillingCountry);

/// <summary>
/// Reads the <see cref="WorkspaceBillingProfile"/> of the <b>current entered workspace</b> (the workspace is never a parameter),
/// <b>inside the caller's tenant unit of work</b>, with no lock. It throws before any data access without an active unit of work
/// or an entered workspace, and returns null when the registry row is not visible. Implemented only by the Workspaces module
/// (ADR-019 §2.5.1); its only caller is Billing's trial provisioning (B01 §5.1). The result is read once and never copied.
/// </summary>
public interface IWorkspaceBillingProfileQuery
{
    Task<WorkspaceBillingProfile?> GetCurrentAsync(CancellationToken cancellationToken);
}
