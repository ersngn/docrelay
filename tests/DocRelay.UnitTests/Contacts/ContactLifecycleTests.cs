using DocRelay.Contacts.Domain.Contacts;

namespace DocRelay.UnitTests.Contacts;

/// <summary>D10 lifecycle and I-8 versioning at the domain level (DOM-06, DOM-07, DOM-08; design §5.1, §5.4).</summary>
public sealed class ContactLifecycleTests
{
    private static readonly Guid Workspace = Guid.CreateVersion7();
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = T0.AddMinutes(5);

    private static Contact Active(string? externalRef = "CRM-1") => Contact.Create(
        Guid.CreateVersion7(), Workspace, ContactRules.Person, "Ayşe Yılmaz", new EmailAddress("Ayse@Example.TEST", "ayse@example.test"),
        "tr", externalRef, T0);

    [Fact]
    public void A_new_contact_is_active_at_version_one_with_one_clock_value()
    {
        var contact = Active();
        Assert.Null(contact.ArchivedAt);
        Assert.Equal(1, contact.Version);
        Assert.Equal(T0, contact.CreatedAt);
        Assert.Equal(T0, contact.UpdatedAt);
    }

    [Fact]
    public void DOM_06_archive_and_restore_transition_once_and_conflict_otherwise()
    {
        var active = Active();
        var archive = ContactLifecycle.Archive(active);
        Assert.Equal(ContactDecisionKind.Change, archive.Kind);
        var archived = archive.Apply(T1);
        Assert.Equal(T1, archived.ArchivedAt);
        Assert.Equal(2, archived.Version);

        Assert.Equal(ContactDecisionKind.StateConflict, ContactLifecycle.Archive(archived).Kind);
        Assert.Equal(ContactDecisionKind.StateConflict, ContactLifecycle.Restore(active).Kind);

        var restored = ContactLifecycle.Restore(archived).Apply(T1.AddMinutes(1));
        Assert.Null(restored.ArchivedAt);
        Assert.Equal(3, restored.Version);
    }

    [Fact]
    public void DOM_06_an_archived_contact_cannot_be_updated_even_when_nothing_would_change()
    {
        var archived = ContactLifecycle.Archive(Active()).Apply(T1);
        Assert.Equal(ContactDecisionKind.StateConflict, ContactLifecycle.Update(archived, new ContactChanges()).Kind);
        Assert.Equal(ContactDecisionKind.StateConflict,
            ContactLifecycle.Update(archived, new ContactChanges { DisplayName = "Other" }).Kind);
    }

    [Fact]
    public void DOM_07_an_update_with_the_effective_state_unchanged_is_a_no_op()
    {
        var contact = Active();
        var same = new ContactChanges
        {
            Type = ContactRules.Person,
            DisplayName = "Ayşe Yılmaz",
            Email = new EmailAddress("Ayse@Example.TEST", "ayse@example.test"),
            Locale = "tr",
            ExternalRef = Optional.Of<string?>("CRM-1"),
        };
        Assert.Equal(ContactDecisionKind.NoChange, ContactLifecycle.Update(contact, same).Kind);
        Assert.Equal(ContactDecisionKind.NoChange, ContactLifecycle.Update(contact, new ContactChanges()).Kind);
    }

    [Fact]
    public void DOM_07_clearing_an_absent_reference_is_a_no_op_but_clearing_a_present_one_is_a_change()
    {
        var without = Active(externalRef: null);
        Assert.Equal(ContactDecisionKind.NoChange,
            ContactLifecycle.Update(without, new ContactChanges { ExternalRef = Optional.Of<string?>(null) }).Kind);

        var with = Active();
        var clear = ContactLifecycle.Update(with, new ContactChanges { ExternalRef = Optional.Of<string?>(null) });
        Assert.Equal(ContactDecisionKind.Change, clear.Kind);
        Assert.Null(clear.Apply(T1).ExternalRef);
    }

    [Fact]
    public void DOM_07_an_email_case_change_is_a_change_of_the_kept_value_but_not_of_the_key()
    {
        var contact = Active();
        var decision = ContactLifecycle.Update(contact, new ContactChanges { Email = new EmailAddress("ayse@example.test", "ayse@example.test") });
        Assert.Equal(ContactDecisionKind.Change, decision.Kind);
        var next = decision.Apply(T1);
        Assert.Equal("ayse@example.test", next.Email);
        Assert.Equal(contact.EmailNormalized, next.EmailNormalized);
    }

    [Fact]
    public void DOM_08_an_effective_update_increments_the_version_once_and_keeps_identity()
    {
        var contact = Active();
        var next = ContactLifecycle.Update(contact, new ContactChanges { DisplayName = "Ayşe Kaya", Locale = "en" }).Apply(T1);
        Assert.Equal(contact.Version + 1, next.Version);
        Assert.Equal(T1, next.UpdatedAt);
        Assert.Equal(contact.Id, next.Id);
        Assert.Equal(contact.WorkspaceId, next.WorkspaceId);
        Assert.Equal(contact.CreatedAt, next.CreatedAt);
        Assert.Equal("Ayşe Kaya", next.DisplayName);
        Assert.Equal("en", next.Locale);
        Assert.Equal(contact.Email, next.Email);
    }

    [Fact]
    public void A_no_op_or_conflict_decision_cannot_be_applied()
    {
        var contact = Active();
        Assert.Throws<InvalidOperationException>(() => ContactLifecycle.Update(contact, new ContactChanges()).Apply(T1));
        Assert.Throws<InvalidOperationException>(() => ContactLifecycle.Restore(contact).Apply(T1));
    }
}

/// <summary>Security review M-4: no PII-bearing Contacts type prints a name, email, reference, search term or key.</summary>
public sealed class ContactRedactionUnitTests
{
    [Fact]
    public void PII_bearing_types_print_identifiers_only()
    {
        const string Name = "Sentinelname", Email = "sentinel@example.test", Reference = "SENTINEL-REF", Retry = "sentinel-retry-aaaaaaaaaaaa";
        var contact = Contact.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), ContactRules.Person, Name, new EmailAddress(Email, Email), "tr", Reference,
            DateTimeOffset.UnixEpoch);
        var idempotency = new DocRelay.BuildingBlocks.Application.Idempotency.IdempotencyRequest("CreateContact", Retry, new byte[32]);
        var input = new DocRelay.Contacts.Application.Contacts.ContactInput("person", Name, Email, "tr", Reference);
        object[] values =
        [
            contact,
            new EmailAddress(Email, Email),
            new ContactChanges { DisplayName = Name, Email = new EmailAddress(Email, Email), ExternalRef = Optional.Of<string?>(Reference) },
            new DocRelay.Contacts.Application.Contacts.ContactListFilter(false, "sentinelname", Email),
            new DocRelay.Contacts.Application.Contacts.CreateContactCommand(Guid.CreateVersion7(), input, idempotency),
            new DocRelay.Contacts.Application.Contacts.UpdateContactCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), new("\"x\""),
                new DocRelay.Contacts.Application.Contacts.ContactPatchInput(null, Name, Email, null, true, Reference)),
            new DocRelay.Contacts.Application.Contacts.ArchiveContactCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), new("\"x\""), idempotency),
            new DocRelay.Contacts.Application.Contacts.RestoreContactCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), new("\"x\""), idempotency),
            DocRelay.Contacts.Application.Contacts.ContactDetails.From(contact),
        ];
        foreach (var value in values)
        {
            var text = value.ToString()!;
            foreach (var secret in new[] { Name, Email, Reference, Retry, "sentinelname" })
            {
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
