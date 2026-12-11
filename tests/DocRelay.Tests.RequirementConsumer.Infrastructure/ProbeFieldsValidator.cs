using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Tests.RequirementConsumer.Application;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Tests.RequirementConsumer.Infrastructure;

/// <summary>
/// The consumer's validator (T01 design §5.3 step 3): calls the port and reports only InvalidRequest problems (400); the
/// outcome is discarded when it returns. Paths and codes are the codec's (FluentRequestValidator keeps them, TM-68).
/// </summary>
public sealed class ProbeFieldsValidator : AbstractValidator<ProbeFieldsCommand>
{
    /// <summary>NoInlining: the weak reference is created in its own frame, so no stack slot of the rule keeps the outcome.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RecordWeakly(ProbeObservations observations, RequirementFieldListOutcome outcome) => observations.ValidatorOutcome(outcome);

    public ProbeFieldsValidator(IRequirementFieldCodec codec, ProbeObservations observations)
    {
        RuleFor(static c => c).Custom((command, context) =>
        {
            observations.Record("validator", command.FieldsJson);
            var outcome = codec.ParseList(command.FieldsJson, ProbeLimits.PathPrefix, ProbeLimits.MaxProblems);
            if (observations.CheckRetention)
            {
                RecordWeakly(observations, outcome);
            }

            foreach (var problem in outcome.Problems.Where(static p => p.Class == RequirementFieldProblemClass.InvalidRequest))
            {
                context.AddFailure(new ValidationFailure(problem.Path, problem.Code) { ErrorCode = problem.Code });
            }
        });
    }
}

public static class RequirementConsumerRegistration
{
    /// <summary>Test-only registration (TestApiHost): command, authorizer, validator, and the evidence singletons.</summary>
    public static IServiceCollection AddRequirementConsumerProbe(this IServiceCollection services)
    {
        services.AddSingleton<ProbeObservations>();
        services.AddSingleton<ProbeCodecWitness>();
        services.AddCommandHandler<ProbeFieldsCommand, ProbeFieldsResult, ProbeFieldsHandler>();
        services.AddRequestAuthorizer<ProbeFieldsCommand, ProbeFieldsAuthorizer>();
        services.AddRequestValidator<ProbeFieldsCommand, ProbeFieldsValidator>();
        return services;
    }
}
