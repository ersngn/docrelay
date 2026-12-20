using System.Text.Json;

namespace DocRelay.Billing.Infrastructure.Entitlements;

/// <summary>
/// Reads the features snapshot (design §5.2): <c>{"operations":[…],"storageOverageBasisPoints":n}</c>. Fail-closed: malformed,
/// missing or non-string entries grant nothing.
/// </summary>
internal static class PlanFeatures
{
    public static bool GrantsOperation(string? features, string operationName)
    {
        if (string.IsNullOrEmpty(features))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(features);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("operations", out var operations)
                || operations.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var operation in operations.EnumerateArray())
            {
                if (operation.ValueKind == JsonValueKind.String && string.Equals(operation.GetString(), operationName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
