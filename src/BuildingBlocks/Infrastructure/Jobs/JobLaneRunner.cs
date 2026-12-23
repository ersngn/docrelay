using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// One gated lane of this Worker process (ADR-016 Amendment A2). Before <b>every</b> claim it checks the gate and the pause, so a closed or
/// paused lane uses no attempt. The lane pauses, doubling up to a cap, when
/// <list type="bullet">
/// <item>the provider is unavailable (every request would fail now), or</item>
/// <item><see cref="JobLaneOptions.UncertainLimit"/> different jobs ended unknown in a provider call since the provider last gave a
/// definite answer: a provider that takes requests and then hangs would otherwise use up the whole backlog. After such a pause one job
/// is tried; if it ends the same way, the lane pauses again.</item>
/// </list>
/// Any definite answer ends a run of uncertain results, and also resets the pause unless it is one that every request would get (a
/// rejected login): that one pauses the lane as well. A result without a provider call (an old marker, an expired job) does not count, and one job counts
/// once, so a single bad job never pauses the lane. The state is per process and is lost on restart. Used by one loop only.
/// </summary>
public sealed class JobLaneRunner
{
    private readonly JobLane _lane;
    private readonly JobOrchestrator _orchestrator;
    private readonly IJobLaneGate _gate;
    private readonly JobRuntimeOptions _runtime;
    private readonly JobLaneOptions _options;
    private readonly TimeProvider _clock;

    private readonly HashSet<Guid> _uncertain = [];
    private DateTimeOffset? _pausedUntil;
    private TimeSpan _nextPause;
    private bool _probing;

    internal JobLaneRunner(JobLane lane, JobOrchestrator orchestrator, IJobLaneGate gate, JobRuntimeOptions runtime, JobLaneOptions options, TimeProvider clock)
    {
        _lane = lane;
        _orchestrator = orchestrator;
        _gate = gate;
        _runtime = runtime;
        _options = options;
        _clock = clock;
        _nextPause = options.Pause;
    }

    /// <summary>Claims and processes due jobs of the lane until none is due, the gate closes, the lane pauses or the cycle limit is reached.</summary>
    public async Task<JobLaneCycleReport> RunCycleAsync(CancellationToken cancellationToken)
    {
        var claimed = 0;
        while (claimed < _runtime.MaxJobsPerCycle)
        {
            if (_gate.ClosedReason() is { } reason) // before the pause: whoever closes the lane during one learns at once that it is closed
            {
                return new JobLaneCycleReport(claimed, reason, null);
            }

            if (_pausedUntil is { } until)
            {
                if (_clock.GetUtcNow() < until)
                {
                    return new JobLaneCycleReport(claimed, null, until);
                }

                _pausedUntil = null;
            }

            if (await _orchestrator.RunNextAsync(_lane, cancellationToken).ConfigureAwait(false) is not { } step)
            {
                break;
            }

            claimed++;
            Observe(step);
        }

        return new JobLaneCycleReport(claimed, null, _pausedUntil);
    }

    private void Observe(JobStepReport step)
    {
        if (step.ProviderResult is not { } result)
        {
            return;
        }

        if (result.ProviderAnswered)
        {
            _uncertain.Clear();
            _probing = false;
            if (!result.ProviderUnavailable)
            {
                _nextPause = _options.Pause;
            }
        }

        if (result.Kind == ExternalStepResultKind.Unknown)
        {
            _uncertain.Add(step.JobId);
            if (_probing || _uncertain.Count >= _options.UncertainLimit)
            {
                _uncertain.Clear();
                _probing = true;
                Pause();
            }
        }
        else if (result.ProviderUnavailable)
        {
            Pause();
        }
    }

    private void Pause()
    {
        _pausedUntil = _clock.GetUtcNow() + _nextPause;
        _nextPause = TimeSpan.FromTicks(Math.Min(_nextPause.Ticks * 2, _options.PauseCap.Ticks));
    }
}
