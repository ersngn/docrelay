namespace DocRelay.Api;

/// <summary>
/// Marker for <c>WebApplicationFactory&lt;ApiEntryPoint&gt;</c>. Avoids the ambiguous global
/// <c>Program</c> type when a test project references both the API and Worker hosts.
/// </summary>
public sealed class ApiEntryPoint;
