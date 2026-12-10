namespace DocRelay.Contacts.Domain.Contacts;

/// <summary>
/// A workspace contact (C01). Immutable value: every transition returns a new instance. <see cref="Id"/>,
/// <see cref="WorkspaceId"/> and <see cref="CreatedAt"/> never change (I-2); there is no delete, archive keeps the row (I-3).
/// Times come from the database clock (I-8). The display-name search key is not part of the aggregate: the store derives it
/// from <see cref="DisplayName"/> in the same statement (I-7).
/// </summary>
public sealed record Contact
{
    private Contact(
        Guid id, Guid workspaceId, string type, string displayName, string email, string emailNormalized, string locale,
        string? externalRef, DateTimeOffset? archivedAt, long version, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        Id = id;
        WorkspaceId = workspaceId;
        Type = type;
        DisplayName = displayName;
        Email = email;
        EmailNormalized = emailNormalized;
        Locale = locale;
        ExternalRef = externalRef;
        ArchivedAt = archivedAt;
        Version = version;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    public Guid Id { get; }

    public Guid WorkspaceId { get; }

    public string Type { get; private init; }

    public string DisplayName { get; private init; }

    public string Email { get; private init; }

    public string EmailNormalized { get; private init; }

    public string Locale { get; private init; }

    public string? ExternalRef { get; private init; }

    public DateTimeOffset? ArchivedAt { get; private init; }

    public long Version { get; private init; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private init; }

    public bool IsArchived => ArchivedAt is not null;

    /// <summary>Identifiers only: names, emails and references never reach a log through this type (§5.8).</summary>
    public override string ToString() => $"{nameof(Contact)} {{ {Id} }}";

    /// <summary>A new active contact at version 1. The values were validated by <see cref="ContactRules"/>.</summary>
    public static Contact Create(
        Guid id, Guid workspaceId, string type, string displayName, EmailAddress email, string locale, string? externalRef, DateTimeOffset now)
    {
        if (id == Guid.Empty || workspaceId == Guid.Empty)
        {
            throw new ArgumentException("A contact needs its id and workspace.");
        }

        return new Contact(id, workspaceId, type, displayName, email.Value, email.Normalized, locale, externalRef, null, 1, now, now);
    }

    /// <summary>Rebuilds a persisted contact (the store's mapping only).</summary>
    public static Contact FromPersisted(
        Guid id, Guid workspaceId, string type, string displayName, string email, string emailNormalized, string locale,
        string? externalRef, DateTimeOffset? archivedAt, long version, DateTimeOffset createdAt, DateTimeOffset updatedAt) =>
        new(id, workspaceId, type, displayName, email, emailNormalized, locale, externalRef, archivedAt, version, createdAt, updatedAt);

    internal Contact Next(ContactChanges changes, DateTimeOffset? archivedAt, DateTimeOffset now) => this with
    {
        Type = changes.Type ?? Type,
        DisplayName = changes.DisplayName ?? DisplayName,
        Email = changes.Email?.Value ?? Email,
        EmailNormalized = changes.Email?.Normalized ?? EmailNormalized,
        Locale = changes.Locale ?? Locale,
        ExternalRef = changes.ExternalRef.IsSet ? changes.ExternalRef.Value : ExternalRef,
        ArchivedAt = archivedAt,
        Version = Version + 1,
        UpdatedAt = now,
    };
}

/// <summary>
/// The three-state value of a PATCH property (CR-C01-01): omitted, or set to a value (which may be null when the contract
/// allows it). The smallest representation; no generic PATCH framework.
/// </summary>
public readonly record struct Optional<T>
{
    internal Optional(T value)
    {
        IsSet = true;
        Value = value;
    }

    public bool IsSet { get; }

    public T Value { get; }

    public override string ToString() => IsSet ? "Optional { set }" : "Optional { omitted }";
}

/// <summary>Factory of <see cref="Optional{T}"/>; <c>default</c> is the omitted state.</summary>
public static class Optional
{
    public static Optional<T> Of<T>(T value) => new(value);
}

/// <summary>Validated PATCH changes: a null member (or an omitted <see cref="ExternalRef"/>) keeps the current value.</summary>
public sealed record ContactChanges
{
    public string? Type { get; init; }

    public string? DisplayName { get; init; }

    public EmailAddress? Email { get; init; }

    public string? Locale { get; init; }

    public Optional<string?> ExternalRef { get; init; }

    public override string ToString() => $"{nameof(ContactChanges)} {{ redacted }}";
}

public enum ContactDecisionKind
{
    Change,
    NoChange,
    StateConflict,
}

/// <summary>
/// A lifecycle decision taken against the locked current row (design §5.4 step 4). Only a <see cref="ContactDecisionKind.Change"/>
/// is applied, with the clock read after that decision (step 5), so a no-op or a conflict never reads the clock or writes.
/// </summary>
public sealed class ContactDecision
{
    private readonly Contact? _current;
    private readonly ContactChanges? _changes;
    private readonly DateTimeOffset? _archivedAt;
    private readonly bool _archive;

    private ContactDecision(ContactDecisionKind kind, Contact? current = null, ContactChanges? changes = null, bool archive = false, DateTimeOffset? archivedAt = null)
    {
        Kind = kind;
        _current = current;
        _changes = changes;
        _archive = archive;
        _archivedAt = archivedAt;
    }

    public ContactDecisionKind Kind { get; }

    internal static ContactDecision NoChange { get; } = new(ContactDecisionKind.NoChange);

    internal static ContactDecision StateConflict { get; } = new(ContactDecisionKind.StateConflict);

    internal static ContactDecision Change(Contact current, ContactChanges changes, bool archive, DateTimeOffset? archivedAt) =>
        new(ContactDecisionKind.Change, current, changes, archive, archivedAt);

    /// <summary>The next state with <paramref name="now"/> (the database clock read after the decision).</summary>
    public Contact Apply(DateTimeOffset now)
    {
        if (Kind != ContactDecisionKind.Change || _current is null || _changes is null)
        {
            throw new InvalidOperationException("Only a change decision can be applied.");
        }

        return _current.Next(_changes, _archive ? now : _archivedAt, now);
    }
}

/// <summary>D10: update only while active; archive active → archived; restore archived → active; anything else conflicts.</summary>
public static class ContactLifecycle
{
    public static ContactDecision Update(Contact current, ContactChanges changes)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(changes);
        if (current.IsArchived)
        {
            return ContactDecision.StateConflict; // even when the PATCH would change nothing (owner decision 5)
        }

        var unchanged =
            (changes.Type is null || changes.Type == current.Type)
            && (changes.DisplayName is null || changes.DisplayName == current.DisplayName)
            && (changes.Email is null || changes.Email.Value.Value == current.Email)
            && (changes.Locale is null || changes.Locale == current.Locale)
            && (!changes.ExternalRef.IsSet || changes.ExternalRef.Value == current.ExternalRef);
        return unchanged ? ContactDecision.NoChange : ContactDecision.Change(current, changes, archive: false, archivedAt: null);
    }

    public static ContactDecision Archive(Contact current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current.IsArchived
            ? ContactDecision.StateConflict
            : ContactDecision.Change(current, new ContactChanges(), archive: true, archivedAt: null);
    }

    public static ContactDecision Restore(Contact current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current.IsArchived
            ? ContactDecision.Change(current, new ContactChanges(), archive: false, archivedAt: null)
            : ContactDecision.StateConflict;
    }
}
