using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Application.Validation;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.IntegrationTests.Idempotency;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Cqrs;

public sealed class PipelineTests
{
    private static readonly Guid WorkspaceA = Guid.Parse("0193f000-0000-7000-8000-00000000000a");
    private static readonly Guid WorkspaceB = Guid.Parse("0193f000-0000-7000-8000-00000000000b");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------- requests, handlers and policies used by the tests (synthetic) ----------

    public sealed record Ping(Guid WorkspaceSelector, string Name) : ICommand<string>;

    public sealed record PublicPing : IQuery<string>, IPublicRequest;

    public sealed record Create(Guid WorkspaceSelector, string Name, IdempotencyRequest Idempotency) : ICommand<Guid>, IIdempotentCommand;

    public sealed class Log
    {
        public List<string> Entries { get; } = [];
    }

    public sealed class PingHandler(Log log, IWorkspaceScope scope) : ICommandHandler<Ping, string>
    {
        public Task<Result<string>> HandleAsync(Ping command, CancellationToken cancellationToken)
        {
            log.Entries.Add("handler");
            return Task.FromResult<Result<string>>($"{command.Name}@{scope.WorkspaceId}");
        }
    }

    public sealed class PublicPingHandler(IWorkspaceScope scope) : IQueryHandler<PublicPing, string>
    {
        public Task<Result<string>> HandleAsync(PublicPing query, CancellationToken cancellationToken) =>
            Task.FromResult<Result<string>>(scope.HasWorkspace ? "scoped" : "unscoped");
    }

    /// <summary>Membership double: subject "member" belongs to workspace A only.</summary>
    public sealed class MembershipAuthorizer(Log log) : IRequestAuthorizer<Ping>, IRequestAuthorizer<Create>
    {
        public Task<AuthorizationDecision> AuthorizeAsync(Ping request, ICurrentActor actor, CancellationToken cancellationToken) =>
            Decide(request.WorkspaceSelector, actor);

        public Task<AuthorizationDecision> AuthorizeAsync(Create request, ICurrentActor actor, CancellationToken cancellationToken) =>
            Decide(request.WorkspaceSelector, actor);

        private Task<AuthorizationDecision> Decide(Guid selector, ICurrentActor actor)
        {
            log.Entries.Add("authorize");
            return Task.FromResult(actor.SubjectId == "member" && selector == WorkspaceA
                ? AuthorizationDecision.AllowWorkspace(selector)
                : AuthorizationDecision.Deny(Error.NotFound));
        }
    }

    public sealed class PingValidator : AbstractValidator<Ping>
    {
        public PingValidator(Log log)
        {
            RuleFor(x => x.Name).Must(_ => { log.Entries.Add("validate"); return true; });
            RuleFor(x => x.Name).NotEmpty().MaximumLength(10);
        }
    }

    public sealed class CreateHandler(Log log) : ICommandHandler<Create, Guid>, IIdempotentHandler<Create, Guid>
    {
        public Func<Result<Guid>> Outcome { get; set; } = () => Guid.CreateVersion7();

        public Task<Result<Guid>> HandleAsync(Create command, CancellationToken cancellationToken)
        {
            log.Entries.Add("create");
            return Task.FromResult(Outcome());
        }

        public IdempotencyReceipt CreateReceipt(Guid result) => new(result, 201);

        public Task<Result<Guid>> ReplayAsync(Create command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
        {
            log.Entries.Add("replay");
            return Task.FromResult<Result<Guid>>(receipt.ResourceId!.Value);
        }
    }

    private sealed class TestActor(string? subject) : ICurrentActor
    {
        public bool IsAuthenticated => subject is not null;

        public ActorAudience Audience => subject is null ? ActorAudience.None : ActorAudience.Business;

        public string? SubjectId => subject;
    }

    private static ServiceProvider Build(string? subject, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Log>();
        services.AddDocRelayCqrs();
        services.AddScoped<ICurrentActor>(_ => new TestActor(subject));
        services.AddScoped<ITenantUnitOfWork, TestTenantUnitOfWork>();
        services.AddCommandHandler<Ping, string, PingHandler>();
        services.AddQueryHandler<PublicPing, string, PublicPingHandler>();
        services.AddRequestAuthorizer<Ping, MembershipAuthorizer>();
        services.AddRequestValidator<Ping, PingValidator>();
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static IdempotencyRequest Key(string key, string payload) =>
        new("probe.create", key, IdempotencyFingerprint.Compute("probe.create", "/probe", System.Text.Encoding.UTF8.GetBytes(payload), null));

    // ---------- dispatcher and order ----------

    [Fact]
    public void Pipeline_order_is_authorization_validation_transaction_idempotency()
    {
        Assert.Equal(
            [typeof(AuthorizationBehavior<,>), typeof(ValidationBehavior<,>), typeof(TransactionBehavior<,>), typeof(IdempotencyBehavior<,>)],
            CqrsServiceCollectionExtensions.PipelineOrder);
    }

    [Fact]
    public async Task Behaviors_run_in_order_before_the_handler()
    {
        await using var provider = Build("member");
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new Ping(WorkspaceA, "ok"), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal($"ok@{WorkspaceA}", result.Value);
        Assert.Equal(["authorize", "validate", "handler"], provider.GetRequiredService<Log>().Entries);
    }

    [Fact]
    public async Task A_request_without_a_handler_is_a_configuration_error()
    {
        await using var provider = Build("member");
        await using var scope = provider.CreateAsyncScope();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")), Ct));
    }

    [Fact]
    public void Duplicate_handler_or_authorizer_registration_is_rejected()
    {
        var services = new ServiceCollection();
        services.AddCommandHandler<Ping, string, PingHandler>();
        services.AddRequestAuthorizer<Ping, MembershipAuthorizer>();

        Assert.Throws<InvalidOperationException>(() => services.AddCommandHandler<Ping, string, PingHandler>());
        Assert.Throws<InvalidOperationException>(() => services.AddRequestAuthorizer<Ping, MembershipAuthorizer>());
    }

    // ---------- authorization (ADR-013 decision 3) ----------

    [Fact]
    public async Task Anonymous_caller_gets_auth_required_and_no_scope()
    {
        await using var provider = Build(subject: null);
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new Ping(WorkspaceA, "ok"), Ct);

        Assert.Equal(ErrorCodes.AuthRequired, result.Error.Code);
        Assert.False(scope.ServiceProvider.GetRequiredService<IWorkspaceScope>().HasWorkspace);
        Assert.Empty(provider.GetRequiredService<Log>().Entries);
    }

    [Fact]
    public async Task Client_selected_workspace_without_membership_is_not_entered()
    {
        await using var provider = Build("member");
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new Ping(WorkspaceB, "ok"), Ct);

        Assert.Equal(ErrorCodes.NotFound, result.Error.Code);
        Assert.False(scope.ServiceProvider.GetRequiredService<IWorkspaceScope>().HasWorkspace);
        Assert.DoesNotContain("handler", provider.GetRequiredService<Log>().Entries);
    }

    [Fact]
    public async Task Authorized_workspace_is_entered_before_the_handler()
    {
        await using var provider = Build("member");
        await using var scope = provider.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new Ping(WorkspaceA, "ok"), Ct);

        Assert.Equal(WorkspaceA, scope.ServiceProvider.GetRequiredService<IWorkspaceScope>().WorkspaceId);
    }

    [Fact]
    public async Task Request_without_an_authorizer_fails_closed()
    {
        await using var provider = Build("member", s => s.AddCommandHandler<Create, Guid, CreateHandler>());
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>()
            .SendAsync(new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")), Ct);

        Assert.Equal(ErrorCodes.Forbidden, result.Error.Code);
        Assert.DoesNotContain("create", provider.GetRequiredService<Log>().Entries);
    }

    [Fact]
    public async Task Public_request_skips_authorization_and_never_has_a_scope()
    {
        await using var provider = Build(subject: null);
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().QueryAsync(new PublicPing(), Ct);

        Assert.Equal("unscoped", result.Value);
    }

    // ---------- validation (FluentValidation adapter) ----------

    [Fact]
    public async Task Validation_failure_returns_stable_field_codes_and_skips_the_handler()
    {
        await using var provider = Build("member");
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new Ping(WorkspaceA, "far-too-long-name"), Ct);

        Assert.Equal(ErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal([new FieldError("name", FieldErrorCodes.TooLong)], result.Error.FieldErrors);
        Assert.DoesNotContain("handler", provider.GetRequiredService<Log>().Entries);
    }

    [Theory]
    [InlineData("NotEmptyValidator", FieldErrorCodes.Required)]
    [InlineData("MaximumLengthValidator", FieldErrorCodes.TooLong)]
    [InlineData("InclusiveBetweenValidator", FieldErrorCodes.OutOfRange)]
    [InlineData("EmailValidator", FieldErrorCodes.InvalidFormat)]
    [InlineData("PredicateValidator", FieldErrorCodes.Invalid)]
    [InlineData(FieldErrorCodes.TooShort, FieldErrorCodes.TooShort)]
    public void FluentValidation_codes_map_to_stable_field_codes(string fluentCode, string expected)
    {
        Assert.Equal(expected, FluentRequestValidator<Ping>.MapCode(fluentCode));
    }

    // ---------- idempotency behavior ----------

    private static ServiceProvider BuildIdempotent(string subject, IIdempotencyStore? store = null) =>
        Build(subject, s =>
        {
            s.AddCommandHandler<Create, Guid, CreateHandler>();
            s.AddRequestAuthorizer<Create, MembershipAuthorizer>();
            if (store is not null)
            {
                s.AddSingleton(store);
            }
        });

    private static async Task<(Result<Guid> Result, Log Log)> Send(ServiceProvider provider, Create command, Func<Result<Guid>>? outcome = null)
    {
        await using var scope = provider.CreateAsyncScope();
        if (outcome is not null)
        {
            ((CreateHandler)scope.ServiceProvider.GetRequiredService<ICommandHandler<Create, Guid>>()).Outcome = outcome;
        }

        return (await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(command, Ct), provider.GetRequiredService<Log>());
    }

    [Fact]
    public async Task Without_a_durable_store_idempotent_commands_fail_closed_with_503()
    {
        await using var provider = BuildIdempotent("member");

        var (result, log) = await Send(provider, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")));

        Assert.Equal(ErrorCodes.ServiceUnavailable, result.Error.Code);
        Assert.DoesNotContain("create", log.Entries);
    }

    [Fact]
    public async Task Same_key_same_payload_replays_and_different_payload_conflicts()
    {
        await using var provider = BuildIdempotent("member", new InMemoryIdempotencyStore(TimeProvider.System));

        var (first, _) = await Send(provider, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")));
        var (again, _) = await Send(provider, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")));
        var (changed, log) = await Send(provider, new Create(WorkspaceA, "y", Key("key-0000000000000001", "y")));

        Assert.Equal(first.Value, again.Value);
        Assert.Equal(ErrorCodes.IdempotencyConflict, changed.Error.Code);
        Assert.Equal(1, log.Entries.Count(e => e == "create"));
        Assert.Equal(1, log.Entries.Count(e => e == "replay"));
    }

    [Fact]
    public async Task Replay_is_reauthorized_first()
    {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        await using var member = BuildIdempotent("member", store);
        await Send(member, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")));

        await using var outsider = BuildIdempotent("outsider", store);
        var (result, log) = await Send(outsider, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")));

        Assert.Equal(ErrorCodes.NotFound, result.Error.Code);
        Assert.DoesNotContain("replay", log.Entries);
    }

    [Fact]
    public async Task Failed_attempt_releases_the_key_for_a_corrected_retry()
    {
        await using var provider = BuildIdempotent("member", new InMemoryIdempotencyStore(TimeProvider.System));

        var (failed, _) = await Send(provider, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")), () => new Error(ErrorCodes.StateConflict));
        var (retried, log) = await Send(provider, new Create(WorkspaceA, "y", Key("key-0000000000000001", "y")));

        Assert.Equal(ErrorCodes.StateConflict, failed.Error.Code);
        Assert.True(retried.IsSuccess);
        Assert.Equal(2, log.Entries.Count(e => e == "create"));
    }

    [Fact]
    public async Task Handler_exception_keeps_the_key_in_progress_so_an_unknown_outcome_never_runs_twice()
    {
        await using var provider = BuildIdempotent("member", new InMemoryIdempotencyStore(TimeProvider.System));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            Send(provider, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")), () => throw new TimeoutException()));
        var (retried, log) = await Send(provider, new Create(WorkspaceA, "x", Key("key-0000000000000001", "x")));

        Assert.Equal(ErrorCodes.OperationInProgress, retried.Error.Code);
        Assert.Equal(1, log.Entries.Count(e => e == "create"));
    }

    [Fact]
    public void Idempotency_keys_follow_the_contract()
    {
        Assert.True(IdempotencyRequest.IsValidKey(new string('k', 16)));
        Assert.True(IdempotencyRequest.IsValidKey(new string('k', 120)));
        Assert.False(IdempotencyRequest.IsValidKey(new string('k', 15)));
        Assert.False(IdempotencyRequest.IsValidKey(new string('k', 121)));
        Assert.False(IdempotencyRequest.IsValidKey("key with spaces 0001"));
        Assert.False(IdempotencyRequest.IsValidKey("anahtar-çğüşöı-00001"));
        Assert.False(IdempotencyRequest.IsValidKey(null));
    }

    [Fact]
    public void Fingerprint_covers_operation_resource_payload_and_precondition()
    {
        var payload = "{\"name\":\"x\"}"u8.ToArray();
        var baseline = IdempotencyFingerprint.Compute("op", "/a", payload, "\"v1\"");

        Assert.Equal(baseline, IdempotencyFingerprint.Compute("op", "/a", payload, "\"v1\""));
        Assert.NotEqual(baseline, IdempotencyFingerprint.Compute("op2", "/a", payload, "\"v1\""));
        Assert.NotEqual(baseline, IdempotencyFingerprint.Compute("op", "/b", payload, "\"v1\""));
        Assert.NotEqual(baseline, IdempotencyFingerprint.Compute("op", "/a", "{\"name\":\"y\"}"u8.ToArray(), "\"v1\""));
        Assert.NotEqual(baseline, IdempotencyFingerprint.Compute("op", "/a", payload, "\"v2\""));
        // Length-prefixing: moving bytes between fields changes the digest.
        Assert.NotEqual(IdempotencyFingerprint.Compute("op", "/ab", [], null), IdempotencyFingerprint.Compute("op", "/a", "b"u8.ToArray(), null));
    }
}
