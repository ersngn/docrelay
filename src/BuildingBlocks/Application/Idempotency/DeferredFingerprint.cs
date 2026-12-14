using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DocRelay.BuildingBlocks.Application.Idempotency;

/// <summary>
/// ADR-021 decision 3: a request-scoped, write-once holder of exactly 32 digest bytes. It allocates and owns its buffer,
/// copies in on <see cref="TryFill"/> and out on <see cref="TryCopyTo"/>, and never exposes the buffer: no member returns
/// an array, <see cref="Memory{T}"/> or <see cref="ReadOnlyMemory{T}"/> over it. A fill claims the slot with an atomic
/// compare-and-exchange Empty → Writing, copies, then publishes Filled with a release write; readers accept only Filled.
/// </summary>
public sealed class FingerprintSlot
{
    public const int Length = 32;

    private const int Empty = 0;
    private const int Writing = 1;
    private const int Filled = 2;

    private readonly byte[] _digest = new byte[Length];
    private int _state;

    public bool IsFilled => Volatile.Read(ref _state) == Filled;

    /// <summary>Copies exactly 32 bytes in, once. False for a second fill or a wrong length (a defect: the caller fails closed).</summary>
    public bool TryFill(ReadOnlySpan<byte> digest)
    {
        if (digest.Length != Length || Interlocked.CompareExchange(ref _state, Writing, Empty) != Empty)
        {
            return false;
        }

        digest.CopyTo(_digest);
        Volatile.Write(ref _state, Filled);
        return true;
    }

    /// <summary>Copies the digest out. False while unfilled (or being written).</summary>
    public bool TryCopyTo(Span<byte> destination)
    {
        if (destination.Length < Length || Volatile.Read(ref _state) != Filled)
        {
            return false;
        }

        _digest.CopyTo(destination);
        return true;
    }

    public override string ToString() => $"{nameof(FingerprintSlot)} {{ Filled = {IsFilled} }}";
}

/// <summary>ADR-021 decision 2: a command whose fingerprint is deferred exposes its slot; exactly one validator fills it.</summary>
public interface IDeferredFingerprintCommand : IIdempotentCommand
{
    FingerprintSlot FingerprintSlot { get; }
}

/// <summary>
/// The ADR-021 decision 4 encoding: SHA-256 over a sequence of fields, each its byte length (4 bytes, big-endian, signed)
/// followed by its bytes, exactly as <see cref="IdempotencyFingerprint.Compute"/> writes its fields. The first field is the
/// domain-separation tag (<see cref="CanonicalV1"/> or <see cref="RawV1"/>). Text is encoded to UTF-8 (no byte-order mark)
/// through a pooled buffer in bounded chunks after <see cref="Encoding.GetByteCount(string)"/> gives the length prefix, so
/// hashing allocates nothing proportional to the payload and no copy of it exists.
/// </summary>
public sealed class DeferredFingerprintWriter : IDisposable
{
    public const string CanonicalV1 = "canonical-v1";
    public const string RawV1 = "raw-v1";

    private const int ChunkChars = 2048;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _finished;

    public DeferredFingerprintWriter(string tag)
    {
        if (tag is not (CanonicalV1 or RawV1))
        {
            throw new ArgumentException("Unknown fingerprint tag.", nameof(tag));
        }

        AppendText(tag);
    }

    /// <summary>One length-prefixed text field (UTF-8).</summary>
    public void AppendText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        WriteLength(Utf8.GetByteCount(text));
        var buffer = ArrayPool<byte>.Shared.Rent(Utf8.GetMaxByteCount(ChunkChars));
        try
        {
            var encoder = Utf8.GetEncoder();
            var remaining = text.AsSpan();
            while (true)
            {
                var take = Math.Min(remaining.Length, ChunkChars);
                var last = take == remaining.Length;
                encoder.Convert(remaining[..take], buffer, flush: last, out var used, out var written, out _);
                _hash.AppendData(buffer.AsSpan(0, written));
                remaining = remaining[used..];
                if (last && remaining.IsEmpty)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>One length-prefixed field of raw bytes.</summary>
    public void AppendBytes(ReadOnlySpan<byte> bytes)
    {
        WriteLength(bytes.Length);
        _hash.AppendData(bytes);
    }

    /// <summary>One field holding a 32-bit integer: the prefix <c>00 00 00 04</c> followed by the value, big-endian.</summary>
    public void AppendInt32(int value)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, value);
        AppendBytes(field);
    }

    /// <summary>The digest; callable once.</summary>
    public byte[] Finish()
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _finished = true;
        return _hash.GetHashAndReset();
    }

    public void Dispose() => _hash.Dispose();

    private void WriteLength(int length)
    {
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, length);
        _hash.AppendData(prefix);
    }
}
