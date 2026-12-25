using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M13: only Beta implements what Beta's Contracts declare, or derives from it.

    namespace ImplementsAPortOfBeta
    {
        internal sealed class Foreign : IInvitation
        {
            public Task<bool> LockAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        }
    }

    namespace ImplementsAPortOfBetaInABase
    {
        internal abstract class Base : IInvitation
        {
            public Task<bool> LockAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        }

        internal sealed class Foreign : Base;
    }

    namespace DerivesFromATypeOfBeta
    {
        internal sealed record Foreign : Beta.Contracts.Cases.DerivesFromATypeOfBeta.Open;
    }

    // M14: inside the component an implementation of Alpha's port names no interface of Beta.

    namespace NamesBetasPort
    {
        internal sealed class Access(IQuota quota) : AccessBase
        {
            public Task GoAsync() => quota.ReleaseAsync(1, default);
        }
    }

    namespace NamesBetasPortInAStaticHelper
    {
        internal sealed class Access : AccessBase
        {
            public Task GoAsync(object quota) => Helper.GoAsync(quota);
        }

        internal static class Helper
        {
            public static Task GoAsync(object quota) => ((IQuota)quota).ReleaseAsync(1, default);
        }
    }

    namespace NamesBetasPortBehindAnOwnInterface
    {
        internal interface IStep
        {
            Task RunAsync();
        }

        internal sealed class QuotaStep(IQuota quota) : IStep
        {
            public Task RunAsync() => quota.ReleaseAsync(1, default);
        }

        internal sealed class Access(IStep step) : AccessBase
        {
            public Task GoAsync() => step.RunAsync();
        }
    }

    namespace NamesBetasPortInASubtype
    {
        internal class Step
        {
            public virtual Task RunAsync() => Task.CompletedTask;
        }

        internal sealed class QuotaStep(IQuota quota) : Step
        {
            public override Task RunAsync() => quota.ReleaseAsync(1, default);
        }

        internal sealed class Access(Step step) : AccessBase
        {
            public Task GoAsync() => step.RunAsync();
        }
    }

    namespace NamesBetasPortInAnExecutorsWork
    {
        internal sealed class Access(IControlPlaneTransaction transaction) : AccessBase
        {
            public Task<int> GoAsync(object quota, CancellationToken ct) => transaction.ExecuteAsync(
                ControlPlaneTransactionOptions.Unscoped,
                async token =>
                {
                    await ((IQuota)quota).ReleaseAsync(1, token);
                    return TransactionOutcome.Commit(1);
                },
                ct);
        }
    }

    // M15: BuildingBlocks by allow-list.

    namespace UsesTheDispatcherInAPort
    {
        internal sealed class Access(IDispatcher dispatcher) : AccessBase
        {
            public string? Go() => dispatcher.ToString();
        }
    }

    namespace PublishesInAPort
    {
        internal sealed class Access(IOutbox outbox) : AccessBase
        {
            public Task GoAsync() => outbox.EnqueueAsync("event", new IntegrationEventMetadata(Guid.Empty, 1, Guid.Empty), default);
        }
    }

    namespace UsesATypeOnNoList
    {
        internal sealed class Access : AccessBase
        {
            public TimeSpan Go() => new IdempotencyOptions().ReplayWindow;
        }
    }

    // M19: what EF Core and the options system run around the data access, although nothing names it.

    namespace InterceptorLocates
    {
        internal sealed class Interceptor(IServiceProvider services) : IInterceptor
        {
            public object? Go() => services.GetService(typeof(string));
        }
    }

    namespace DerivedInterceptorLocates
    {
        internal sealed class Interceptor(IServiceProvider services) : DbCommandInterceptor
        {
            public object? Go() => services.GetService(typeof(string));
        }
    }

    namespace ValidatorLocates
    {
        internal sealed class Validator(IServiceProvider services) : IValidateOptions<IdempotencyOptions>
        {
            public ValidateOptionsResult Validate(string? name, IdempotencyOptions options) => services.GetService(typeof(string)) is null ? ValidateOptionsResult.Skip : ValidateOptionsResult.Success;
        }
    }

    namespace DerivedValidatorLocates
    {
        internal sealed class Validator(IServiceProvider services) : ValidateOptions<string>(null, static _ => true, "no")
        {
            public object? Go() => services.GetService(typeof(string));
        }
    }

    namespace DesignTimeFactoryLocates
    {
        /// <summary>Correct: only the EF Core tools use it. It is no implementation of a DocRelay abstraction, so it stays outside the closure.</summary>
        internal sealed class Factory : IDesignTimeDbContextFactory<AlphaDbContext>
        {
            public AlphaDbContext CreateDbContext(string[] args) => new ServiceCollection().AddDbContext<AlphaDbContext>().BuildServiceProvider().GetRequiredService<AlphaDbContext>();
        }
    }

    // M20: every step of the closure.

    namespace LocatesInAStaticHelper
    {
        internal sealed class Access : AccessBase
        {
            public object? Go(object services) => Helper.Find(services);
        }

        internal static class Helper
        {
            public static object? Find(object services) => ((IServiceProvider)services).GetService(typeof(string));
        }
    }

    namespace LocatesBehindAnOwnInterface
    {
        internal interface IStep
        {
            object? Run();
        }

        internal sealed class Step(IServiceProvider services) : IStep
        {
            public object? Run() => services.GetService(typeof(string));
        }

        internal sealed class Access(IStep step) : AccessBase
        {
            public object? Go() => step.Run();
        }
    }

    namespace LocatesInASubtype
    {
        internal abstract class Step
        {
            public abstract object? Run();
        }

        internal sealed class ProviderStep(IServiceProvider services) : Step
        {
            public override object? Run() => services.GetService(typeof(string));
        }

        internal sealed class Access(Step step) : AccessBase
        {
            public object? Go() => step.Run();
        }
    }

    namespace LocatesInALambda
    {
        internal sealed class Access : AccessBase
        {
            public Func<object, object?> Go() => static services => ((IServiceProvider)services).GetService(typeof(string));
        }
    }

    namespace LocatesInAnIterator
    {
        internal sealed class Access : AccessBase
        {
            public IEnumerable<object?> Go(object services)
            {
                yield return ((IServiceProvider)services).GetService(typeof(string));
            }
        }
    }

    namespace LocatesInALocalFunction
    {
        internal sealed class Access : AccessBase
        {
            public object? Go(object services)
            {
                return Find();

                object? Find() => ((IServiceProvider)services).GetService(typeof(string));
            }
        }
    }

    namespace LocatesAfterAnAwait
    {
        internal sealed class Access : AccessBase
        {
            public async Task<object?> GoAsync(object services)
            {
                await Task.Yield();
                return ((IServiceProvider)services).GetService(typeof(string));
            }
        }
    }

    namespace HoldsAroundANestedType
    {
        internal static class Outer
        {
            internal static Action? Held;

            internal sealed class Inner;
        }

        internal sealed class Access : AccessBase
        {
            public object Go() => new Outer.Inner();
        }
    }

    namespace HoldsInAGeneratedTypeThatNothingNames
    {
        internal sealed class Access : AccessBase
        {
            [CompilerGenerated]
            private static class Cache
            {
                internal static Action? Held;
            }
        }
    }

    // M21: how an implementation is made.

    namespace MadeByAFactoryLambda
    {
        internal sealed class Access : AccessBase;

        internal static class Registration
        {
            public static void Add(IServiceCollection services) => services.AddScoped<IAlphaAccess>(static _ => new Access());
        }
    }

    namespace MadeByAFactoryMethod
    {
        internal sealed class Access : AccessBase;

        internal static class Registration
        {
            public static void Add(IServiceCollection services) => services.AddScoped(Make);

            private static IAlphaAccess Make(IServiceProvider services) => new Access();
        }
    }

    namespace MadeByActivatorUtilities
    {
        internal sealed class Access : AccessBase;

        internal static class Registration
        {
            public static void Add(IServiceCollection services) => services.AddScoped<IAlphaAccess>(static p => ActivatorUtilities.CreateInstance<Access>(p));
        }
    }

    namespace MadeWithAKeyedProvider
    {
        internal sealed class Access : AccessBase;

        internal static class Registration
        {
            public static IAlphaAccess Make(IKeyedServiceProvider services) => new Access();
        }
    }

    namespace MadeWithTheProviderClass
    {
        internal sealed class Access : AccessBase;

        internal static class Registration
        {
            public static IAlphaAccess Make(ServiceProvider services) => new Access();
        }
    }

    namespace RegisteredByType
    {
        /// <summary>Correct.</summary>
        internal sealed class Access : AccessBase;

        internal static class Registration
        {
            public static void Add(IServiceCollection services) => services.Replace(ServiceDescriptor.Scoped<IAlphaAccess, Access>());
        }
    }

    // The registration class of Automation's port as it is, and four copies that locate a service while they register.

    namespace RegistersLikeAutomation
    {
        /// <summary>Correct.</summary>
        internal static class Registration
        {
            public static IServiceCollection Add(IServiceCollection services)
            {
                services.AddOptions<IdempotencyOptions>().BindConfiguration("section");
                services.AddSingleton<AlphaStore>();
                services.Replace(ServiceDescriptor.Scoped<IAlphaAccess, AlphaAccess>());
                return services;
            }
        }
    }

    namespace RegistersWithAFactoryLambda
    {
        internal static class Registration
        {
            public static IServiceCollection Add(IServiceCollection services) => services.AddScoped<IAlphaAccess>(static p => new AlphaAccess(p.GetRequiredService<AlphaStore>()));
        }
    }

    namespace RegistersWithAFactoryMethod
    {
        internal static class Registration
        {
            public static IServiceCollection Add(IServiceCollection services) => services.AddScoped(Make);

            private static IAlphaAccess Make(IServiceProvider services) => new AlphaAccess(null!);
        }
    }

    namespace RegistersWithABuiltProvider
    {
        /// <summary>No parameter shows the provider.</summary>
        internal static class Registration
        {
            public static IServiceCollection Add(IServiceCollection services)
            {
                var store = services.BuildServiceProvider().GetRequiredService<AlphaStore>();
                return services.AddSingleton<IAlphaAccess>(new AlphaAccess(store));
            }
        }
    }

    namespace RegistersWithAScopeFactory
    {
        internal static class Registration
        {
            public static IServiceCollection Add(IServiceCollection services)
            {
                services.AddOptions<IdempotencyOptions>().Configure<IServiceScopeFactory>(static (options, scopes) => scopes.CreateScope().Dispose());
                return services.AddScoped<IAlphaAccess, AlphaAccess>();
            }
        }
    }
}
