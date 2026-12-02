using Amazon.Runtime;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>A control-plane call's safe outcome: a classified response and, on success, the SDK value.</summary>
public sealed record ControlResult<T>(ProviderResponse Response, T? Value)
{
    public bool Succeeded => Response.Kind == ResponseKind.Success && Value is not null;
}

/// <summary>
/// Every control-plane SDK request (credential resolution, STS, IAM, KMS metadata, tagging, Access Analyzer,
/// S3 Control) goes through <see cref="CallAsync"/>, which applies the same controls as data-plane requests:
/// <list type="bullet">
/// <item>refused after a stop, and refused past the run deadline (the budget's clock);</item>
/// <item>a budget reservation first (<see cref="RequestClass.ControlPlane"/>; KMS API calls also add one KMS
/// estimate), journaled before dispatch;</item>
/// <item>the atomic final dispatch check (<see cref="StopController.TryBeginDispatch"/>);</item>
/// <item>cancellation linked to the stop token;</item>
/// <item>sanitized classification of every SDK exception: no message, ARN or account id is returned.</item>
/// </list>
/// Without a budget and stop controller (offline adapter tests only), only cancellation and classification apply.
/// </summary>
public sealed class ControlPlane(RequestBudget? budget, StopController? stop)
{
    public async Task<ControlResult<T>> CallAsync<T>(bool kmsBillable, Func<CancellationToken, Task<T>> call, CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(call);
        if (stop?.IsStopped == true)
        {
            return new(ProviderResponse.NotAttempted, null);
        }

        RequestBudget.Reservation? reservation = null;
        if (budget is not null)
        {
            (reservation, _) = budget.TryReserve(new OperationCost(RequestClass.ControlPlane, 0, 0, 0, 0, kmsBillable ? 1 : 0));
            if (reservation is null)
            {
                return new(ProviderResponse.NotAttempted, null);
            }
        }

        StopController.DispatchTicket? ticket = null;
        if (stop is not null)
        {
            ticket = stop.TryBeginDispatch();
            if (ticket is null)
            {
                reservation?.CancelUndispatched();
                return new(ProviderResponse.NotAttempted, null);
            }
        }

        using (ticket)
        {
            using var linked = stop is null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
            try
            {
                var value = await call(linked.Token);
                return new(ProviderResponse.Ok(), value);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                return new(ProviderResponse.Infrastructure(ResponseKind.Cancelled), null);
            }
            catch (AmazonServiceException ex) when (ex.InnerException is HttpRequestException or IOException or TimeoutException)
            {
                return new(RemoteErrorClassifier.FromException(ex.InnerException), null);
            }
            catch (AmazonServiceException ex)
            {
                return new(RemoteErrorClassifier.FromProviderError((int)ex.StatusCode, ex.ErrorCode, ex.Message), null);
            }
            catch (AmazonClientException ex) when (ex.InnerException is HttpRequestException or IOException)
            {
                return new(RemoteErrorClassifier.FromException(ex.InnerException), null);
            }
            catch (AmazonClientException)
            {
                // Credential resolution failures (expired SSO token, missing cache) and client-side errors.
                return new(ProviderResponse.Infrastructure(ResponseKind.CredentialFailure), null);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
            {
                return new(RemoteErrorClassifier.FromException(ex), null);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or System.Xml.XmlException or FormatException
                or InvalidOperationException or ArgumentException or InvalidDataException or System.Formats.Cbor.CborContentException)
            {
                return new(ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse), null);
            }
        }
    }
}
