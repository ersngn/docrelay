namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>The stored form of <see cref="JobLane"/> (<c>messaging.dispatch_queue.lane</c>).</summary>
public static class JobLanes
{
    public static string ToWire(JobLane lane) => lane switch
    {
        JobLane.Default => "default",
        JobLane.Email => "email",
        _ => throw new ArgumentOutOfRangeException(nameof(lane)),
    };

    public static JobLane FromWire(string value) => value switch
    {
        "default" => JobLane.Default,
        "email" => JobLane.Email,
        _ => throw new InvalidOperationException("Unknown job lane."),
    };
}
