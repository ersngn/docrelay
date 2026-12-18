using DocRelay.Templates.Domain.RequirementFields;
using DocRelay.Templates.Domain.Templates;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T02 domain rules (design §6.5–§6.7, OD-T02-14): the list rules of §6.6 (KEY-1, rule level) and the metadata text policy
/// (META-1, rule level). Expectations are written from the design, not from the implementation.
/// </summary>
public sealed class TemplateDomainTests
{
    private static FieldIdentity F(string key, int position) => new(key, position);

    [Fact]
    public void KEY_1_unique_keys_and_contiguous_positions_pass_in_any_array_order()
    {
        Assert.Empty(TemplateFieldListRules.Check([]));
        Assert.Empty(TemplateFieldListRules.Check([F("a", 0)]));
        Assert.Empty(TemplateFieldListRules.Check([F("c", 2), F("a", 0), F("b", 1)]));
        Assert.Empty(TemplateFieldListRules.Check(Enumerable.Range(0, 100).Select(i => F($"k{i}", 99 - i)).ToList()));
    }

    [Fact]
    public void KEY_1_a_repeated_key_is_reported_at_the_later_occurrence()
    {
        Assert.Equal([new FieldListProblem(2, FieldListMember.FieldKey)],
            TemplateFieldListRules.Check([F("a", 0), F("b", 1), F("a", 2)]));
    }

    [Fact]
    public void KEY_1_positions_must_be_distinct_and_below_n()
    {
        Assert.Equal([new FieldListProblem(1, FieldListMember.Position)], TemplateFieldListRules.Check([F("a", 0), F("b", 0)]));
        Assert.Equal([new FieldListProblem(1, FieldListMember.Position)], TemplateFieldListRules.Check([F("a", 0), F("b", 2)]));
        // Not starting at 0: {1, 2} has a position equal to n.
        Assert.Equal([new FieldListProblem(1, FieldListMember.Position)], TemplateFieldListRules.Check([F("a", 1), F("b", 2)]));
        Assert.Equal([new FieldListProblem(0, FieldListMember.Position)], TemplateFieldListRules.Check([F("a", 5)]));
    }

    [Fact]
    public void KEY_1_problems_are_ordered_by_index_then_keys_before_positions()
    {
        Assert.Equal(
            [new FieldListProblem(1, FieldListMember.FieldKey), new FieldListProblem(1, FieldListMember.Position), new FieldListProblem(2, FieldListMember.Position)],
            TemplateFieldListRules.Check([F("a", 0), F("a", 0), F("b", 9)]));
    }

    [Theory]
    [InlineData("Onboarding", "Onboarding")]
    [InlineData("  Spaced\u3000", "Spaced")]
    [InlineData("Cafe\u0301", "Caf\u00e9")] // NFC
    public void META_1_name_is_trimmed_and_normalized(string received, string canonical)
    {
        Assert.Equal(FieldViolation.None, TemplateMetadataPolicy.CheckName(received, out var actual));
        Assert.Equal(canonical, actual);
    }

    [Theory]
    [InlineData("", FieldViolation.Required)]
    [InlineData(" \t\u00a0", FieldViolation.Required)] // whitespace-only name
    [InlineData("a\0b", FieldViolation.Invalid)]
    [InlineData("line\nbreak", FieldViolation.Invalid)] // single-line
    [InlineData("sep\u2028arator", FieldViolation.Invalid)]
    public void META_1_invalid_names_are_rejected(string received, FieldViolation expected)
    {
        Assert.Equal(expected, TemplateMetadataPolicy.CheckName(received, out _));
    }

    [Fact]
    public void META_1_name_lengths_are_checked_on_received_and_canonical_text()
    {
        Assert.Equal(FieldViolation.None, TemplateMetadataPolicy.CheckName(new string('x', 160), out _));
        Assert.Equal(FieldViolation.TooLong, TemplateMetadataPolicy.CheckName(new string('x', 161), out _));
        // Received length counts before trimming: 160 letters plus a space is too long as received.
        Assert.Equal(FieldViolation.TooLong, TemplateMetadataPolicy.CheckName(new string('x', 160) + " ", out _));
        // Code points, not UTF-16 units: 160 astral characters are allowed.
        Assert.Equal(FieldViolation.None, TemplateMetadataPolicy.CheckName(string.Concat(Enumerable.Repeat("\U0001F600", 160)), out _));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("   ", "")] // whitespace-only clears the description (R3-4)
    [InlineData("a\r\nb\rc", "a\nb\nc")]
    [InlineData("tab\there", "tab\there")]
    public void META_1_description_is_multiline_and_may_be_cleared(string received, string canonical)
    {
        Assert.Equal(FieldViolation.None, TemplateMetadataPolicy.CheckDescription(received, out var actual));
        Assert.Equal(canonical, actual);
    }

    [Theory]
    [InlineData("bell\u0007", FieldViolation.Invalid)]
    [InlineData("nul\0", FieldViolation.Invalid)]
    public void META_1_description_rejects_other_controls(string received, FieldViolation expected)
    {
        Assert.Equal(expected, TemplateMetadataPolicy.CheckDescription(received, out _));
    }

    [Fact]
    public void META_1_description_length_limit_is_2000_code_points()
    {
        Assert.Equal(FieldViolation.None, TemplateMetadataPolicy.CheckDescription(new string('d', 2000), out _));
        Assert.Equal(FieldViolation.TooLong, TemplateMetadataPolicy.CheckDescription(new string('d', 2001), out _));
    }

    [Fact]
    public void Template_create_requires_a_canonical_name_and_starts_as_a_version_1_draft()
    {
        var now = DateTimeOffset.UnixEpoch;
        var template = Template.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "Name", now);
        Assert.Equal((TemplateStatus.Draft, 1L, (Guid?)null), (template.Status, template.Version, template.CurrentPublishedVersionId));
        Assert.Throws<ArgumentException>(() => Template.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), " Name", now));
        Assert.Equal(2L, template.WithMetadataChange("Other", now).Version);
        Assert.Equal(1L, template.Touched(now.AddSeconds(1)).Version);
    }

    [Fact]
    public void T03_publish_moves_the_template_to_published_and_bumps_its_version_never_from_archived()
    {
        var now = DateTimeOffset.UnixEpoch;
        var template = Template.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "Name", now);
        var version = Guid.CreateVersion7();
        var published = template.Published(version, now);
        Assert.Equal((TemplateStatus.Published, version, 2L), (published.Status, published.CurrentPublishedVersionId, published.Version));
        var again = published.Published(Guid.CreateVersion7(), now); // a republish keeps the published state and bumps again
        Assert.Equal((TemplateStatus.Published, 3L), (again.Status, again.Version));
        Assert.Throws<InvalidOperationException>(() => template.Archived(now).Published(version, now));
        Assert.Throws<InvalidOperationException>(() => template.Published(Guid.Empty, now));
    }

    [Fact]
    public void T03_archive_is_terminal_keeps_the_pointer_and_bumps_the_version()
    {
        var now = DateTimeOffset.UnixEpoch;
        var version = Guid.CreateVersion7();
        var published = Template.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "Name", now).Published(version, now);
        var archived = published.Archived(now);
        Assert.Equal((TemplateStatus.Archived, version, 3L, true), (archived.Status, archived.CurrentPublishedVersionId, archived.Version, archived.IsArchived));
        Assert.Throws<InvalidOperationException>(() => archived.Archived(now));
    }

    [Fact]
    public void T03_only_the_open_draft_is_promoted_and_its_counter_moves_once()
    {
        var now = DateTimeOffset.UnixEpoch;
        var draft = new TemplateRevision(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 1, TemplateStatus.Draft, null, 4, "D", now);
        var promoted = draft.Promoted(now.AddSeconds(1));
        Assert.Equal((draft.Id, TemplateStatus.Published, now.AddSeconds(1), 5L, "D"), (promoted.Id, promoted.Status, promoted.PublishedAt, promoted.Version, promoted.Description));
        Assert.Throws<InvalidOperationException>(() => promoted.Promoted(now));
    }
}
