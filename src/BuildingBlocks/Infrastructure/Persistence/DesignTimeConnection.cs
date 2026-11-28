namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Placeholder for design-time factories (<c>dotnet ef migrations add</c>), which build the model
/// without connecting. The host name is in the reserved <c>.invalid</c> TLD, so it can never resolve.
/// </summary>
public static class DesignTimeConnection
{
    public const string Placeholder = "Host=design-time.invalid;Database=docrelay_design_time";
}
