using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Messaging;

internal static class EmailGateReplacement
{
    /// <summary>The real Worker has its own gate for the email lane (N01), and a lane has exactly one. A test that drives the lane with probe jobs puts its gate in that
    /// one's place, with the lane's runner.</summary>
    public static IServiceCollection ReplaceEmailGate<TGate>(this IServiceCollection services)
        where TGate : class, IJobLaneGate
    {
        services.RemoveAll<JobLaneGateRegistration>();
        services.RemoveAllKeyed<JobLaneRunner>(JobLane.Email);
        return services.AddJobLaneGate<TGate>(JobLane.Email);
    }
}
