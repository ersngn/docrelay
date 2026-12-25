namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M38: a job type that is made outside a pinned declaration. The ownership tests look for static fields and would not see the first two.

    namespace JobTypeMadeInAMethod
    {
        internal static class Jobs
        {
            public static async Task GoAsync(IJobScheduler scheduler)
            {
                await Task.Yield();
                var type = new ModuleJobType("alpha.made", JobLane.Default, ExternalOutcomePolicy.None);
                _ = (scheduler, type);
            }
        }
    }

    namespace JobTypeHandedOut
    {
        internal static class Jobs
        {
            public static ModuleJobType Release => new("alpha.handed_out", JobLane.Default, ExternalOutcomePolicy.None);
        }
    }

    namespace JobTypeUsed
    {
        /// <summary>Correct here. The test puts the same use into Beta.</summary>
        internal static class Jobs
        {
            public static string Name() => AlphaJobs.Release.Name;
        }
    }

    namespace JobTypeOfAnotherModule
    {
        internal static class Jobs
        {
            internal static readonly ModuleJobType Expire = new("beta.expire", JobLane.Default, ExternalOutcomePolicy.None);
        }
    }
}
