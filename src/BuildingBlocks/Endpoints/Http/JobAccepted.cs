using DocRelay.BuildingBlocks.Application.Jobs;
using Microsoft.AspNetCore.Http;

namespace DocRelay.BuildingBlocks.Endpoints.Http;

/// <summary>
/// Reusable 202 Accepted response for asynchronous operations (F04-T03, API guide §6). <c>Location</c> equals the
/// receipt's <c>statusUrl</c>, the owning feature's concrete polling resource. "Accepted" is not success of the
/// operation. Platform job endpoints belong to H05; F04 exposes no job URL of its own.
/// </summary>
public static class JobAccepted
{
    public static IResult Result(JobReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return TypedResults.Accepted(receipt.StatusUrl, new JobReceiptDocument(receipt.Id, JobStatuses.ToWire(receipt.Status), receipt.StatusUrl));
    }

    /// <summary>Wire shape of OpenAPI <c>JobReceipt</c> (camelCase via the API serializer).</summary>
    public sealed record JobReceiptDocument(Guid Id, string Status, string StatusUrl);
}
