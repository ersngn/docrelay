namespace DocRelay.Spikes.StorageRemote.Configuration;

/// <summary>Fixed values of the D01 Phase 1 remote harness (runbook §5, §6; resource budget §2.1).</summary>
public static class HarnessConstants
{
    /// <summary>The only Region the harness ever targets. Pinned in code, never read from the environment.</summary>
    public const string Region = "eu-central-1";

    /// <summary>Phase identifier accepted by this harness. No other phase is implemented.</summary>
    public const string Phase = "phase-1";

    public const string ModeVariable = "DOCRELAY_REMOTE_HARNESS_MODE";
    public const string ModeValue = "phase1-execute";
    public const string RunConfigVariable = "DOCRELAY_REMOTE_RUN_CONFIG";
    public const string InvocationVariable = "DOCRELAY_REMOTE_INVOCATION";

    /// <summary>xUnit trait used by CI to exclude remote tests (<c>--filter-not-trait "Category=RemoteAws"</c>).</summary>
    public const string RemoteTraitName = "Category";
    public const string RemoteTraitValue = "RemoteAws";

    /// <summary>The application's canonical upload limit (decimal bytes). The harness never raises it.</summary>
    public const long ApplicationUploadLimitBytes = 25_000_000;

    /// <summary>The single deliberate oversize payload length, used only by named RV-04 boundary cases.</summary>
    public const long BoundaryOversizeBytes = ApplicationUploadLimitBytes + 1;

    public const string TestRunnerPermissionSet = "DrSandboxTestRunner";
    public const string StopPolicyName = "drtest-stop";
    public const string BoundaryPolicyName = "drtest-boundary";
    public const string PurposeTagKey = "docrelay:purpose";
    public const string PurposeTagValue = "d01-remote-validation";
    public const string RunIdTagKey = "docrelay:run-id";
}
