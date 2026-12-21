using DocRelay.Workspaces.Application.Activity;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>U01 design §5.5 filter rules (RD-3) and the cursor digest (RD-4) without a host.</summary>
public sealed class ActivityFiltersTests
{
    [Theory]
    [InlineData("2026-12-21T10:00:00Z", "2026-12-21T10:00:00.0000000+00:00")]
    [InlineData("2026-12-21T13:00:00+03:00", "2026-12-21T10:00:00.0000000+00:00")]
    [InlineData("2026-12-21T10:00:00.123-05:00", "2026-12-21T15:00:00.1230000+00:00")]
    public void Instants_with_an_offset_are_accepted_in_utc(string value, string utc)
    {
        Assert.True(ActivityFilters.TryInstant(value, out var instant));
        Assert.Equal(utc, instant!.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("2026-12-21")]
    [InlineData("2026-12-21T10:00:00")] // no offset
    [InlineData("2026-12-21 10:00:00Z")]
    [InlineData("21/12/2026")]
    [InlineData("2026-13-21T10:00:00Z")]
    [InlineData("")]
    public void Instants_without_an_offset_or_malformed_are_refused(string value) => Assert.False(ActivityFilters.TryInstant(value, out _));

    [Theory]
    [InlineData("workspace.updated", true)]
    [InlineData("unknown.but_well_formed", true)]
    [InlineData("Workspace.Updated", false)]
    [InlineData("workspace", false)]
    [InlineData("workspace.", false)]
    [InlineData("workspace.updated;drop", false)]
    [InlineData("", false)]
    public void Action_codes_follow_the_catalog_pattern(string value, bool valid) => Assert.Equal(valid, ActivityFilters.IsActionCode(value));

    [Fact]
    public void An_action_code_longer_than_100_is_refused() =>
        Assert.False(ActivityFilters.IsActionCode("a." + new string('b', 99)));

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", true)]
    [InlineData("0193f3a1-7c1e-7000-8000-000000000001", true)]
    [InlineData("0193f3a17c1e70008000000000000001", false)] // only the canonical form
    [InlineData("{0193f3a1-7c1e-7000-8000-000000000001}", false)]
    [InlineData("nope", false)]
    public void Resource_ids_are_canonical_uuids(string value, bool valid) => Assert.Equal(valid, ActivityFilters.TryResourceId(value, out _));

    /// <summary>RD-4: every effective filter is part of the cursor binding; equal filters give equal digests.</summary>
    [Fact]
    public void The_digest_changes_with_every_filter()
    {
        var resource = Guid.CreateVersion7();
        var at = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var digests = new[]
        {
            ActivityFilters.Digest(new(null, null, null, null)),
            ActivityFilters.Digest(new(resource, null, null, null)),
            ActivityFilters.Digest(new(null, "workspace.updated", null, null)),
            ActivityFilters.Digest(new(null, null, at, null)),
            ActivityFilters.Digest(new(null, null, null, at)),
            ActivityFilters.Digest(new(null, null, at, at.AddSeconds(1))),
        };
        Assert.Equal(digests.Length, digests.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ActivityFilters.Digest(new(resource, "a.b", at, at)), ActivityFilters.Digest(new(resource, "a.b", at, at)));
    }

    [Fact]
    public void A_collection_filter_has_no_effective_filter_before_K01() =>
        Assert.Null(ActivityFilters.Effective(new ListActivityQuery(Guid.CreateVersion7(), new(25, null), Guid.CreateVersion7().ToString(), null, null, null, null)));
}
