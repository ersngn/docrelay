using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Endpoints.Http;
using Microsoft.AspNetCore.Http;

namespace DocRelay.UnitTests.Idempotency;

/// <summary>
/// ADR-021 decision 8 (IDM-9 golden part): the eager fingerprint path of every existing idempotent command stays
/// byte-identical. The digests below were computed with the code of <c>main</c> <c>b0368ff</c> (unchanged in this branch
/// when they were pinned) for fixed synthetic inputs, through the same two entry points the existing commands use:
/// <see cref="IdempotencyFingerprint.Compute"/> and <see cref="IdempotencyKeys.Create{TPayload}"/>. The three
/// <c>Compute</c> values were also reproduced by an independent Python implementation of the length-prefixed encoding.
/// </summary>
public sealed class EagerFingerprintGoldenTests
{
    private const string Workspace = "0192a3b4-c5d6-7e8f-9a0b-1c2d3e4f5a6b";
    private const string Contact = "0192a3b4-c5d6-7e8f-9a0b-aaaaaaaaaaaa";

    private sealed record ContactLikeBody(string? Type, string? DisplayName, string? Email, string? Locale, bool ExternalRefPresent, string? ExternalRef);

    private sealed record Empty;

    [Fact]
    public void Compute_is_pinned()
    {
        Assert.Equal("c5be38342011eb28ad6418b3ee816d517c1adda015322b603f787e023611b033", Hex(IdempotencyFingerprint.Compute("CreateContact", Workspace, "{\"a\":1}"u8, null)));
        Assert.Equal("ff8acd749190be91f7e3de77f690d6636a6248a586b6a9c4220e297ddd315b71", Hex(IdempotencyFingerprint.Compute("ArchiveContact", $"{Workspace}/{Contact}", "{}"u8, "\"v1.etag\"")));
        Assert.Equal("e4e56e6462cd8deedd2396a0911237a66d148ec355ab9f957b1e0054ceec39a1", Hex(IdempotencyFingerprint.Compute("X", "", [], "")));
    }

    [Fact]
    public void IdempotencyKeys_create_is_pinned_for_the_contacts_shapes()
    {
        var create = IdempotencyKeys.Create(Http(ifMatch: null), "CreateContact", Workspace,
            new ContactLikeBody("person", "Synthetic Person", "synthetic@example.test", "en", false, null));
        Assert.Equal("66154f647f77008dc15be16111bcf5e5d281a498b5c359d80dfa2424f436fca2", Hex(create.Fingerprint.Span));
        var archive = IdempotencyKeys.Create(Http(ifMatch: "\"v1.abc\""), "ArchiveContact", $"{Workspace}/{Contact}", new Empty());
        Assert.Equal("8e8c810f22df04cde5ca875b834e3f9ac9b0f35e4825a53c249333d60652eb4d", Hex(archive.Fingerprint.Span));
        var restoreStar = IdempotencyKeys.Create(Http(ifMatch: "*"), "RestoreContact", $"{Workspace}/{Contact}", new Empty());
        Assert.Equal("1858ace4980e26bfe1f592d7b222d094080d2dd474ce580cb57998701a870299", Hex(restoreStar.Fingerprint.Span));
    }

    private static DefaultHttpContext Http(string? ifMatch)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers[IdempotencyKeys.HeaderName] = "synthetic-key-0123456789";
        if (ifMatch is not null)
        {
            http.Request.Headers.IfMatch = ifMatch;
        }

        return http;
    }

    private static string Hex(ReadOnlySpan<byte> digest) => Convert.ToHexStringLower(digest);
}
