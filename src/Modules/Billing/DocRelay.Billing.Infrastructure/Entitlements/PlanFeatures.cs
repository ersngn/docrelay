using System.Text.Json;

namespace DocRelay.Billing.Infrastructure.Entitlements;

/// <summary>
/// Reads the features snapshot (design §5.2): <c>{"operations":[…],"storageOverageBasisPoints":n}</c>. Fail-closed: malformed,
/// missing or non-string entries grant nothing; a missing, non-integer or out-of-range allowance is 0 (bound = limit).
/// </summary>
public static class PlanFeatures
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

    /// <summary>The existing-delivery allowance in basis points (0..10000); anything else, or a missing value, is 0.</summary>
    public static int StorageOverageBasisPoints(string? features)
    {
        if (string.IsNullOrEmpty(features))
        {
            return 0;
        }

        try
        {
            using var document = JsonDocument.Parse(features);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("storageOverageBasisPoints", out var value)
                   && value.ValueKind == JsonValueKind.Number
                   && value.TryGetInt32(out var points)
                   && points is >= 0 and <= 10_000
                ? points
                : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
