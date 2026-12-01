using System.Reflection;
using System.Runtime.ExceptionServices;
using Amazon.S3;

namespace DocRelay.Spikes.StorageScanner.Fixtures;

/// <summary>
/// Deterministic fault injection and call recording for <see cref="IAmazonS3"/> (DispatchProxy, no new
/// dependency). Calls are forwarded to a real client unless an override answers them, so a test can let a
/// real PUT happen and then break the verification that follows. Without a target every call throws, which
/// proves that a code path never reaches the SDK.
/// </summary>
public class S3Interceptor : DispatchProxy
{
    private IAmazonS3? _target;
    private Func<MethodInfo, object?[]?, IAmazonS3?, object?>? _override;

    /// <summary>Every invoked interface method with its first argument (the request), in order.</summary>
    public List<(string Method, object? Request)> Calls { get; } = [];

    public static (IAmazonS3 Client, S3Interceptor Interceptor) Wrap(IAmazonS3? target, Func<MethodInfo, object?[]?, IAmazonS3?, object?>? @override = null)
    {
        var client = Create<IAmazonS3, S3Interceptor>();
        var interceptor = (S3Interceptor)(object)client;
        interceptor._target = target;
        interceptor._override = @override;
        return (client, interceptor);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name != nameof(IDisposable.Dispose))
        {
            lock (Calls)
            {
                Calls.Add((targetMethod.Name, args is { Length: > 0 } ? args[0] : null));
            }
        }
        if (_override?.Invoke(targetMethod, args, _target) is { } answer)
        {
            return answer;
        }
        if (_target is null)
        {
            if (targetMethod.Name == nameof(IDisposable.Dispose))
            {
                return null;
            }
            throw new InvalidOperationException($"Unexpected S3 call: {targetMethod.Name}");
        }
        try
        {
            return targetMethod.Invoke(_target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }
}
