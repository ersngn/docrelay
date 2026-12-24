namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M12: Beta's event is named by its handler and at its one registration, nowhere else.

    namespace EventInAMapper { internal static class Mapper { public static Guid Map(BetaOpened opened) => opened.Id; } }

    namespace EventInAnEndpoint { internal static class Endpoints { public static void Map(List<Delegate> routes) => routes.Add(static (BetaOpened opened) => opened.Level); } }

    namespace EventInAPort { internal sealed class Access : AccessBase { public object Go() => new BetaOpened(Guid.Empty, QuotaLevel.Free); } }

    namespace EventInALambda { internal static class Other { public static Func<object, bool> Go() => static value => value is BetaOpened; } }

    namespace EventInAField { internal sealed class Other { internal BetaOpened? Last; } }

    namespace RegisteredTwice
    {
        internal static class Registration
        {
            public static void Add(IServiceCollection services) => services.AddIntegrationEventHandler<BetaOpened, BetaOpenedHandler>(BetaOpened.Name, "second");
        }
    }

    namespace HandledTwice
    {
        internal sealed class SecondHandler : IIntegrationEventHandler<BetaOpened>
        {
            public Task<Result<bool>> HandleAsync(IntegrationEventContext context, BetaOpened payload, CancellationToken cancellationToken) => Task.FromResult<Result<bool>>(true);
        }
    }

    // The next ones have a second event of Beta, with a handler and a registration of its own.

    namespace HandlerNamesAnotherEvent
    {
        internal sealed class ClosedHandler(BetaOpenedHandler opened) : IIntegrationEventHandler<Beta.Contracts.Cases.SecondEvent.BetaClosed>
        {
            public Task<Result<bool>> HandleAsync(IntegrationEventContext context, Beta.Contracts.Cases.SecondEvent.BetaClosed payload, CancellationToken cancellationToken) =>
                opened.HandleAsync(context, new BetaOpened(payload.Id, QuotaLevel.Free), cancellationToken);
        }

        internal static class Registration
        {
            public static void Add(IServiceCollection services) =>
                services.AddIntegrationEventHandler<Beta.Contracts.Cases.SecondEvent.BetaClosed, ClosedHandler>(Beta.Contracts.Cases.SecondEvent.BetaClosed.Name, "alpha");
        }
    }

    namespace TwoEventsWithTheirHandlers
    {
        /// <summary>Correct: each handler names its own event, and what belongs to that event.</summary>
        internal sealed class ClosedHandler : IIntegrationEventHandler<Beta.Contracts.Cases.SecondEvent.BetaClosed>
        {
            public Task<Result<bool>> HandleAsync(IntegrationEventContext context, Beta.Contracts.Cases.SecondEvent.BetaClosed payload, CancellationToken cancellationToken)
            {
                Beta.Contracts.Cases.SecondEvent.ClosedBy by = payload.By;
                return Task.FromResult<Result<bool>>(by.UserId != Guid.Empty);
            }
        }

        internal static class Registration
        {
            public static void Add(IServiceCollection services) =>
                services.AddIntegrationEventHandler<Beta.Contracts.Cases.SecondEvent.BetaClosed, ClosedHandler>(Beta.Contracts.Cases.SecondEvent.BetaClosed.Name, "alpha");
        }
    }

    // The next ones stand in for the correct registration: the test takes that one out.

    namespace RegistersAnotherHandler
    {
        internal sealed class OtherHandler : IIntegrationEventHandler<BetaOpened>
        {
            public Task<Result<bool>> HandleAsync(IntegrationEventContext context, BetaOpened payload, CancellationToken cancellationToken) => Task.FromResult<Result<bool>>(true);
        }

        internal static class Registration
        {
            public static void Add(IServiceCollection services) => services.AddIntegrationEventHandler<BetaOpened, OtherHandler>(BetaOpened.Name, "alpha");
        }
    }

    namespace RegistersAnotherName
    {
        internal static class Registration
        {
            public static void Add(IServiceCollection services) => services.AddIntegrationEventHandler<BetaOpened, BetaOpenedHandler>("beta.closed", "alpha");
        }
    }

    namespace RegistersAComputedName
    {
        internal static class Registration
        {
            public static void Add(IServiceCollection services, string prefix) => services.AddIntegrationEventHandler<BetaOpened, BetaOpenedHandler>(prefix + BetaOpened.Name, "alpha");
        }
    }

    namespace RegistersAChosenName
    {
        internal static class Registration
        {
            public static void Add(IServiceCollection services, bool old) => services.AddIntegrationEventHandler<BetaOpened, BetaOpenedHandler>(old ? "beta.old" : BetaOpened.Name, "alpha");
        }
    }

    namespace NamesTheEventBesideTheRegistration
    {
        internal static class Registration
        {
            public static object Add(IServiceCollection services)
            {
                services.AddIntegrationEventHandler<BetaOpened, BetaOpenedHandler>(BetaOpened.Name, "alpha");
                return typeof(BetaOpened);
            }
        }
    }

    namespace RegistersInItsOwnWay
    {
        /// <summary>Correct: the literal stands in a chain of calls, before an argument that is computed.</summary>
        internal static class Registration
        {
            public static IServiceCollection Add(IServiceCollection services) => services.AddSingleton<AlphaStore>().AddIntegrationEventHandler<BetaOpened, BetaOpenedHandler>(BetaOpened.Name, string.Concat("al", "pha"));
        }
    }
}
