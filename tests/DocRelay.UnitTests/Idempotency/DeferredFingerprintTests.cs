using System.Reflection;
using System.Runtime.InteropServices;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.UnitTests.Idempotency;

/// <summary>
/// ADR-021 (accepted 2026-12-14) primitives, T02 matrix IDM-7 (encoding), IDM-8 (slot immutability) and the unfilled-slot
/// part of IDM-6. Expected digests were computed by an independent Python implementation of decision 4, not by this code.
/// </summary>
public sealed class DeferredFingerprintTests
{
    private const string Resource = "0192a3b4-c5d6-7e8f-9a0b-1c2d3e4f5a6b";

    private static byte[] Canonical(string ifMatch, string name, string description, params string[] fields)
    {
        using var writer = new DeferredFingerprintWriter(DeferredFingerprintWriter.CanonicalV1);
        writer.AppendText("CreateTemplate");
        writer.AppendText(Resource);
        writer.AppendText(ifMatch);
        writer.AppendText(name);
        writer.AppendText(description);
        writer.AppendInt32(fields.Length);
        foreach (var field in fields)
        {
            writer.AppendText(field);
        }

        return writer.Finish();
    }

    private static byte[] Raw(string ifMatch, string name, string description, byte[] fieldsBytes)
    {
        using var writer = new DeferredFingerprintWriter(DeferredFingerprintWriter.RawV1);
        writer.AppendText("CreateTemplate");
        writer.AppendText(Resource);
        writer.AppendText(ifMatch);
        writer.AppendText(name);
        writer.AppendText(description);
        writer.AppendBytes(fieldsBytes);
        return writer.Finish();
    }

    [Fact]
    public void IDM_7_canonical_v1_encoding_matches_the_independent_computation()
    {
        var digest = Canonical("", "Onboarding", "Bring your documents", "{\"fieldKey\":\"a\"}", "{\"fieldKey\":\"b\",\"label\":\"\u00e7\U0001F600\"}");
        Assert.Equal("6cce2a13bbc0aba3645351bcf6870a8635f820e3d09b19c754c33dc17cae3dc6", Convert.ToHexStringLower(digest));
    }

    [Fact]
    public void IDM_7_raw_v1_encoding_matches_the_independent_computation()
    {
        var digest = Raw("\"v1.x\"", "N", "", "[ {\"a\" :1} ]"u8.ToArray());
        Assert.Equal("9d657f286802015d84e009ed02461db7d222cd1c010bb0cc98cd70bfca608561", Convert.ToHexStringLower(digest));
    }

    [Fact]
    public void IDM_7_chunked_text_encoding_is_exact_across_a_surrogate_pair_at_the_chunk_boundary()
    {
        using var writer = new DeferredFingerprintWriter(DeferredFingerprintWriter.CanonicalV1);
        writer.AppendText(new string('x', 2047) + "\U0001F600" + new string('y', 3000));
        Assert.Equal("4f4146f1c3c7ec1f9c2b8788099b8ddf54346efb75813a23772baa799ae68eb6", Convert.ToHexStringLower(writer.Finish()));
    }

    [Fact]
    public void IDM_7_each_bound_input_changes_the_digest_and_the_encoding_is_unambiguous()
    {
        var baseline = Canonical("", "N", "D", "f1", "f2");
        Assert.NotEqual(baseline, Canonical("\"v1.e\"", "N", "D", "f1", "f2")); // If-Match
        Assert.NotEqual(baseline, Canonical("", "M", "D", "f1", "f2")); // name
        Assert.NotEqual(baseline, Canonical("", "N", "E", "f1", "f2")); // description
        Assert.NotEqual(baseline, Canonical("", "N", "D", "f2", "f1")); // array order
        Assert.NotEqual(baseline, Canonical("", "N", "D", "f1")); // count
        Assert.NotEqual(Canonical("", "N", "D", "ab", "c"), Canonical("", "N", "D", "a", "bc")); // length prefixes
        Assert.NotEqual(Canonical("", "N", "Df", "1"), Canonical("", "N", "D", "f1")); // description/field boundary
        var raw = Raw("", "N", "D", "[1]"u8.ToArray());
        Assert.NotEqual(raw, Raw("x", "N", "D", "[1]"u8.ToArray())); // raw-v1 binds If-Match
        Assert.NotEqual(raw, Raw("", "M", "D", "[1]"u8.ToArray())); // raw-v1 binds the envelope
        Assert.NotEqual(raw, Raw("", "N", "D", "[ 1]"u8.ToArray())); // raw-v1 binds the exact bytes
        // Domain separation (decision 4): the same inputs under the two tags differ; equality would need a collision.
        Assert.NotEqual(Canonical("", "N", "D"), RawWithCount("", "N", "D"));
    }

    private static byte[] RawWithCount(string ifMatch, string name, string description)
    {
        using var writer = new DeferredFingerprintWriter(DeferredFingerprintWriter.RawV1);
        foreach (var text in new[] { "CreateTemplate", Resource, ifMatch, name, description })
        {
            writer.AppendText(text);
        }

        writer.AppendInt32(0);
        return writer.Finish();
    }

    [Fact]
    public void IDM_8_the_slot_is_write_once_and_rejects_a_wrong_length()
    {
        var slot = new FingerprintSlot();
        Assert.False(slot.TryCopyTo(new byte[32]));
        Assert.False(slot.TryFill(new byte[31]));
        Assert.True(slot.TryFill(Enumerable.Repeat((byte)1, 32).ToArray()));
        Assert.False(slot.TryFill(Enumerable.Repeat((byte)2, 32).ToArray()));
        var copy = new byte[32];
        Assert.True(slot.TryCopyTo(copy));
        Assert.All(copy, b => Assert.Equal(1, b));
    }

    [Fact]
    public void IDM_8_the_slot_owns_its_bytes()
    {
        var source = Enumerable.Repeat((byte)7, 32).ToArray();
        var slot = new FingerprintSlot();
        Assert.True(slot.TryFill(source));
        source[0] = 99; // the caller's array changes after the fill
        var first = new byte[32];
        Assert.True(slot.TryCopyTo(first));
        first[1] = 99; // a reader's copy changes
        var second = new byte[32];
        Assert.True(slot.TryCopyTo(second));
        Assert.All(second, b => Assert.Equal(7, b));
    }

    [Fact]
    public async Task IDM_8_two_concurrent_fills_exactly_one_succeeds()
    {
        for (var round = 0; round < 200; round++)
        {
            var slot = new FingerprintSlot();
            using var start = new ManualResetEventSlim();
            var fills = Enumerable.Range(1, 4).Select(i => Task.Run(() =>
            {
                start.Wait();
                return slot.TryFill(Enumerable.Repeat((byte)i, 32).ToArray());
            })).ToArray();
            start.Set();
            var results = await Task.WhenAll(fills);
            Assert.Equal(1, results.Count(static r => r));
            var copy = new byte[32];
            Assert.True(slot.TryCopyTo(copy));
            Assert.Single(copy.Distinct()); // never a mix of two fills
        }
    }

    [Fact]
    public void IDM_8_no_public_member_exposes_the_slot_buffer()
    {
        var exposing = new[] { typeof(byte[]), typeof(Memory<byte>), typeof(ReadOnlyMemory<byte>), typeof(ArraySegment<byte>) };
        Assert.DoesNotContain(typeof(FingerprintSlot).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
            m => m is PropertyInfo p && exposing.Contains(p.PropertyType) || m is MethodInfo mi && exposing.Contains(mi.ReturnType));
        Assert.DoesNotContain(typeof(FingerprintSlot).GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
            f => f.Name != nameof(FingerprintSlot.Length));

        var request = new IdempotencyRequest("CreateTemplate", "synthetic-key-0123456789", new FingerprintSlot());
        Assert.True(request.IsDeferred);
        Assert.Throws<InvalidOperationException>(() => request.Fingerprint);
        Assert.False(request.TryCopyFingerprint(out _));
        Assert.Equal("IdempotencyRequest { Operation = CreateTemplate }", request.ToString()); // no key, no digest
    }

    [Fact]
    public void IDM_8_a_copied_fingerprint_is_never_backed_by_the_slot()
    {
        var slot = new FingerprintSlot();
        Assert.True(slot.TryFill(new byte[32]));
        var request = new IdempotencyRequest("CreateTemplate", "synthetic-key-0123456789", slot);
        Assert.True(request.TryCopyFingerprint(out var first));
        first[0] = 1;
        Assert.True(request.TryCopyFingerprint(out var second));
        Assert.Equal(0, second[0]);
        Assert.True(MemoryMarshal.TryGetArray<byte>(second, out var segment) && !ReferenceEquals(segment.Array, first));
    }

    [Fact]
    public void Eager_requests_keep_their_digest_and_redacted_text()
    {
        var digest = Enumerable.Range(0, 32).Select(static i => (byte)i).ToArray();
        var eager = new IdempotencyRequest("CreateContact", "synthetic-key-0123456789", digest);
        Assert.False(eager.IsDeferred);
        Assert.Equal(digest, eager.Fingerprint.ToArray());
        Assert.True(eager.TryCopyFingerprint(out var copy));
        Assert.Equal(digest, copy);
        Assert.DoesNotContain("synthetic-key", eager.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task IDM_6_an_unfilled_slot_fails_closed_before_any_reservation()
    {
        var store = new RecordingStore();
        var behavior = new IdempotencyBehavior<DeferredCommand, string>(
            store, new Actor(), new Scope(), new ActiveUnitOfWork(), new IdempotencyOptions(), TimeProvider.System, new Handlers());
        var command = new DeferredCommand(new FingerprintSlot());
        var handlerRan = false;

        var result = await behavior.HandleAsync(command, _ => { handlerRan = true; return Task.FromResult<Result<string>>("x"); },
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.InternalError, result.Error.Code);
        Assert.Equal(0, store.Reservations);
        Assert.False(handlerRan);
    }

    [Fact]
    public async Task A_filled_slot_reserves_with_a_copy_of_its_digest()
    {
        var store = new RecordingStore();
        var behavior = new IdempotencyBehavior<DeferredCommand, string>(
            store, new Actor(), new Scope(), new ActiveUnitOfWork(), new IdempotencyOptions(), TimeProvider.System, new Handlers());
        var slot = new FingerprintSlot();
        Assert.True(slot.TryFill(Enumerable.Repeat((byte)5, 32).ToArray()));

        var result = await behavior.HandleAsync(new DeferredCommand(slot), _ => Task.FromResult<Result<string>>("x"),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, store.Reservations);
        Assert.All(store.LastFingerprint, b => Assert.Equal(5, b));
    }

    private sealed record DeferredCommand(FingerprintSlot FingerprintSlot) : ICommand<string>, IDeferredFingerprintCommand
    {
        public IdempotencyRequest Idempotency { get; } = new("CreateTemplate", "synthetic-key-0123456789", FingerprintSlot);
    }

    private sealed class Handler : ICommandHandler<DeferredCommand, string>, IIdempotentHandler<DeferredCommand, string>
    {
        public Task<Result<string>> HandleAsync(DeferredCommand command, CancellationToken cancellationToken) => Task.FromResult<Result<string>>("x");

        public IdempotencyReceipt CreateReceipt(string result) => new(Guid.Empty, 201);

        public Task<Result<string>> ReplayAsync(DeferredCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
            Task.FromResult<Result<string>>("replay");
    }

    private sealed class Handlers : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ICommandHandler<DeferredCommand, string>) ? new Handler() : null;
    }

    private sealed class RecordingStore : IIdempotencyStore
    {
        public int Reservations { get; private set; }

        public byte[] LastFingerprint { get; private set; } = [];

        public Task<IdempotencyReservation> ReserveAsync(IdempotencyScope scope, ReadOnlyMemory<byte> fingerprint, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            Reservations++;
            LastFingerprint = fingerprint.ToArray();
            return Task.FromResult(new IdempotencyReservation(IdempotencyReservationStatus.Reserved, Guid.CreateVersion7()));
        }

        public Task CompleteAsync(IdempotencyScope scope, Guid reservationId, IdempotencyReceipt receipt, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AbandonAsync(IdempotencyScope scope, Guid reservationId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Actor : ICurrentActor
    {
        public bool IsAuthenticated => true;

        public ActorAudience Audience => ActorAudience.Business;

        public string? SubjectId => "0192a3b4-c5d6-7e8f-9a0b-000000000001";
    }

    private sealed class Scope : IWorkspaceScope
    {
        public Guid? WorkspaceId => Guid.Parse(Resource);
    }

    private sealed class ActiveUnitOfWork : ITenantUnitOfWork
    {
        public bool IsAvailable => true;

        public bool IsActive => true;

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
