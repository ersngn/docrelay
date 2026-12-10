using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Contacts.Application.Contacts;
using DocRelay.Contacts.Endpoints;
using DocRelay.Contacts.Infrastructure.Persistence;
using DocRelay.Workspaces.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.UnitTests.Contacts;

/// <summary>DUP-06 mapper (I-5, m-2), CR-01 body shape (m-7), list terms and digest (D08, m-9) and the C01 permission matrix.</summary>
public sealed class ContactRequestTests
{
    private static PostgresException Postgres(string sqlState, string? constraint) =>
        new("synthetic", "ERROR", "ERROR", sqlState, constraintName: constraint);

    [Fact]
    public void DUP_06_only_23505_on_the_active_email_index_is_a_duplicate_contact_in_either_exception_shape()
    {
        Assert.True(ContactStore.IsActiveEmailDuplicate(Postgres("23505", "uq_contacts_contacts_active_email")));
        Assert.True(ContactStore.IsActiveEmailDuplicate(new DbUpdateException("save", Postgres("23505", "uq_contacts_contacts_active_email"))));
        Assert.True(ContactStore.IsActiveEmailDuplicate(new InvalidOperationException("outer", new DbUpdateException("save", Postgres("23505", "uq_contacts_contacts_active_email")))));
        Assert.False(ContactStore.IsActiveEmailDuplicate(Postgres("23505", "pk_contacts")));
        Assert.False(ContactStore.IsActiveEmailDuplicate(Postgres("23505", "uq_contacts_contacts_workspace_id")));
        Assert.False(ContactStore.IsActiveEmailDuplicate(Postgres("23505", null)));
        Assert.False(ContactStore.IsActiveEmailDuplicate(Postgres("23514", "uq_contacts_contacts_active_email")));
        Assert.False(ContactStore.IsActiveEmailDuplicate(Postgres("40P01", null)));
        Assert.False(ContactStore.IsActiveEmailDuplicate(new InvalidOperationException("no database error")));
    }

    private static Result<ContactsEndpoints.ContactBody> Parse(string json, bool isUpdate)
    {
        using var document = JsonDocument.Parse(json);
        return ContactsEndpoints.Parse(document.RootElement, isUpdate);
    }

    [Fact]
    public void CR_01_update_bodies_track_external_reference_presence_from_one_parse()
    {
        var omitted = Parse("""{"locale":"en"}""", isUpdate: true).Value;
        Assert.False(omitted.ExternalRefPresent);
        var cleared = Parse("""{"externalRef":null}""", isUpdate: true).Value;
        Assert.True(cleared.ExternalRefPresent);
        Assert.Null(cleared.ExternalRef);
        var set = Parse("""{"externalRef":"CRM-9"}""", isUpdate: true).Value;
        Assert.Equal(("CRM-9", true), (set.ExternalRef, set.ExternalRefPresent));
    }

    [Theory]
    [InlineData("""{"externalRef":null}""", false, "externalRef")] // create: null is not allowed
    [InlineData("""{"displayName":null}""", true, "displayName")]
    [InlineData("""{"email":"a@example.test","email":"b@example.test"}""", true, "email")]
    [InlineData("""{"externalRef":"a","externalRef":null}""", true, "externalRef")]
    [InlineData("""{"extra":"x"}""", true, "body")] // unknown names are not echoed
    [InlineData("""{"locale":true}""", true, "locale")]
    [InlineData("""["x"]""", true, "body")]
    [InlineData("""null""", true, "body")]
    public void CR_01_malformed_bodies_are_rejected_with_the_member_named(string json, bool isUpdate, string field)
    {
        var result = Parse(json, isUpdate);
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal(field, Assert.Single(result.Error.FieldErrors).Field); // one error, never amplified
    }

    [Theory]
    [InlineData("", ContactSearch.SearchProblem.Required)]
    [InlineData("   ", ContactSearch.SearchProblem.Required)]
    [InlineData("́̈", ContactSearch.SearchProblem.NoTerm)]
    [InlineData("çağrı", ContactSearch.SearchProblem.None)]
    [InlineData("a@b", ContactSearch.SearchProblem.None)]
    public void SRCH_02_a_present_search_needs_an_effective_term(string search, ContactSearch.SearchProblem expected) =>
        Assert.Equal(expected, ContactSearch.Check(search));

    [Fact]
    public void SRCH_02_the_search_limit_is_160_code_points()
    {
        Assert.Equal(ContactSearch.SearchProblem.None, ContactSearch.Check(new string('a', 160)));
        Assert.Equal(ContactSearch.SearchProblem.TooLong, ContactSearch.Check(new string('a', 161)));
    }

    private static ContactListFilter Filter(string? search, string? archived = null) =>
        ContactSearch.Filter(new ListContactsQuery(Guid.CreateVersion7(), new(25, null), search, archived, null));

    [Fact]
    public void CUR_01_the_digest_binds_every_effective_predicate_and_never_a_raw_term()
    {
        Assert.Equal(new ContactListFilter(false, null, null), Filter(null));
        Assert.Equal(new ContactListFilter(false, "cagri", null), Filter("  Çağrı "));
        Assert.Equal(new ContactListFilter(true, "ayse", "ayse"), Filter("AYSE", "true"));

        // Same name term, different email terms: different digests (owner condition on D08).
        var upper = Filter("A.B");
        var lower = Filter("a.b");
        Assert.Equal(upper.NameTerm, lower.NameTerm);
        Assert.Equal(upper.EmailTerm, lower.EmailTerm);
        var spaced = Filter("a b");
        Assert.Null(spaced.EmailTerm);
        Assert.NotEqual(ContactSearch.Digest(Filter("a.b"), null), ContactSearch.Digest(Filter("a_b"), null));
        Assert.NotEqual(ContactSearch.Digest(new ContactListFilter(false, "ab", "ab"), null), ContactSearch.Digest(new ContactListFilter(false, "ab", null), null));
        Assert.NotEqual(ContactSearch.Digest(Filter(null), null), ContactSearch.Digest(Filter(null, "true"), null));
        Assert.NotEqual(ContactSearch.Digest(Filter(null), null), ContactSearch.Digest(Filter(null), Guid.CreateVersion7()));
        Assert.Equal(ContactSearch.Digest(Filter("PAGE"), null), ContactSearch.Digest(Filter("page"), null));
        var digest = ContactSearch.Digest(Filter("secretterm"), null);
        Assert.DoesNotContain("secretterm", digest, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{64}$", digest);
    }

    private sealed class FakeAccess(WorkspaceAccess? access) : IWorkspaceAccessQuery
    {
        public Task<WorkspaceAccess?> FindForCurrentUserAsync(Guid workspaceId, CancellationToken cancellationToken) => Task.FromResult(access);
    }

    private sealed class Actor : ICurrentActor
    {
        public bool IsAuthenticated => true;

        public string? SubjectId => Guid.CreateVersion7().ToString();

        public ActorAudience Audience => ActorAudience.Business;
    }

    [Theory]
    [InlineData("owner", "active", "active", true, true)]
    [InlineData("admin", "active", "active", true, true)]
    [InlineData("member", "active", "active", true, true)]
    [InlineData("viewer", "active", "active", true, false)]
    [InlineData("owner", "suspended", "active", false, false)]
    [InlineData("member", "removed", "active", false, false)]
    [InlineData("owner", "active", "suspended", false, false)]
    public async Task The_authorizer_applies_the_c01_matrix(string role, string membership, string workspace, bool read, bool write)
    {
        var authorizer = new ContactAuthorizer(new FakeAccess(new WorkspaceAccess(role, membership, workspace)));
        var id = Guid.CreateVersion7();
        var readDecision = await authorizer.AuthorizeAsync(new GetContactQuery(id, Guid.CreateVersion7()), new Actor(), CancellationToken.None);
        var writeDecision = await authorizer.AuthorizeAsync(
            new ArchiveContactCommand(id, Guid.CreateVersion7(), new("\"x\""), new("ArchiveContact", "key-0123456789abcdef", new byte[32])),
            new Actor(), CancellationToken.None);
        Assert.Equal(read, readDecision.IsAllowed);
        Assert.Equal(write, writeDecision.IsAllowed);
        if (read)
        {
            Assert.Equal(id, readDecision.WorkspaceId);
        }

        if (!read)
        {
            Assert.Equal(ErrorCodes.NotFound, readDecision.Error!.Code);
        }

        if (!write)
        {
            Assert.Equal(read ? ErrorCodes.Forbidden : ErrorCodes.NotFound, writeDecision.Error!.Code);
        }
    }

    [Fact]
    public async Task No_membership_or_an_empty_workspace_id_is_404()
    {
        var authorizer = new ContactAuthorizer(new FakeAccess(null));
        var decision = await authorizer.AuthorizeAsync(new GetContactQuery(Guid.CreateVersion7(), Guid.CreateVersion7()), new Actor(), CancellationToken.None);
        Assert.Equal(ErrorCodes.NotFound, decision.Error!.Code);
        var empty = await new ContactAuthorizer(new FakeAccess(new WorkspaceAccess("owner", "active", "active")))
            .AuthorizeAsync(new GetContactQuery(Guid.Empty, Guid.CreateVersion7()), new Actor(), CancellationToken.None);
        Assert.Equal(ErrorCodes.NotFound, empty.Error!.Code);
    }
}
