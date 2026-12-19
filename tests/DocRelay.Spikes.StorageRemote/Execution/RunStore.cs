using System.Globalization;
using System.Text.Json;
using DocRelay.Spikes.StorageRemote.Budget;

namespace DocRelay.Spikes.StorageRemote.Execution;

/// <summary>
/// Fail-closed run accounting (CR-RTH-03): an immutable run attempt with NO automatic resume.
/// <list type="bullet">
/// <item>A run identity (run id + manifest hash) can be claimed exactly once. Any earlier attempt, whether it
/// completed, stopped, crashed or left an unreadable marker, makes a new claim fail: an interrupted run never
/// silently restarts, and a corrupt or missing ledger can never reset a started run's budget.</item>
/// <item>The claim is atomic (create-new), so two processes cannot run the same identity.</item>
/// <item>Every reservation is journaled durably BEFORE dispatch; if the journal cannot be written, the request
/// is refused. The journal supports operator reconciliation after a crash; it is never replayed to resume.</item>
/// <item>The journal is local accounting, not an AWS billing cap, and cleanup never depends on it (runbook §9
/// uses the operator's cleanup identity and the run tags).</item>
/// </list>
/// Continuing after an interrupted attempt needs operator reconciliation and a NEW owner-approved run id and
/// manifest (runbook §9 cleanup first).
/// <para><b>Trust boundary.</b> The guarantee holds relative to ONE canonical run directory on ONE machine: the
/// run configuration names it explicitly (so a copied configuration still points at it), and the store resolves
/// symbolic links and relative aliases to its canonical path before using it. It is a local-filesystem mechanism:
/// it does not prevent a deliberately edited configuration naming another directory, another OS account, or
/// another machine, and it claims no global uniqueness. Those remain operator procedure (runbook).</para>
/// </summary>
public interface IRunStore
{
    /// <summary>Claims the run identity, or returns null with a safe reason.</summary>
    RunAttempt? TryClaim(string runId, string manifestSha256, DateTimeOffset now, out string reason);
}

/// <summary>A claimed attempt: the budget journal plus the final record.</summary>
public abstract class RunAttempt : IBudgetJournal, IDisposable
{
    public abstract void Reserved(long sequence, OperationCost cost, bool isStopProbe);

    public abstract void Adjusted(long sequence, string kind, long storedObjects, long storedBytes, long downloadRefund);

    /// <summary>Records the stop reason (safe text) as soon as the stop takes effect.</summary>
    public abstract void Stopped(string reason, int inFlightAtStop);

    /// <summary>Records the final counters. The attempt still cannot be claimed again.</summary>
    public abstract void Complete(BudgetSnapshot final);

    public abstract void Dispose();
}

/// <summary>One journal line. Ids, counts and safe text only: never a URL, key, credential or account id.</summary>
public sealed record JournalEntry(
    long Sequence, string Kind, string Class, long UploadBytes, long MaxDownloadBytes, long StoredObjects, long StoredBytes,
    long EstimatedKms, bool StopProbe, string? Reason);

/// <summary>Conservative reconciliation totals for the operator.</summary>
public sealed record JournalTotals(
    long Reservations, long PutClass, long GetClass, long StoredObjects, long StoredBytes, long UploadedBytes,
    long MaxDownloadedBytes, long EstimatedKms, long NotDispatched, bool TruncatedTail, bool Completed, bool Stopped, long ControlPlane = 0);

/// <summary>
/// Test seams of <see cref="FileRunStore.TryClaim"/> (D01-T04 deterministic regression tests): each callback runs at its step
/// and may throw (an injected failure) or hold a file open (a concurrent reader). Never set in a real run.
/// </summary>
internal sealed record ClaimHooks(Action<string>? AfterLockCreated = null, Action<string, string>? BeforePublish = null, Action<string>? AfterPublished = null);

/// <summary>File-based store in the operator's run directory (outside the repository).</summary>
public sealed partial class FileRunStore(string directory) : IRunStore
{
    [System.Text.RegularExpressions.GeneratedRegex("^d01-[0-9]{8}-[0-9a-f]{4}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex RunIdShape();

    /// <summary>The canonical run directory: absolute, with every symbolic link resolved.</summary>
    public string CanonicalDirectory { get; } = Canonicalize(directory);

    /// <summary>Resolves every existing path component through symbolic links (bounded), like realpath(3).</summary>
    public static string Canonicalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        var remaining = new Queue<string>(full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
        var hops = 0;
        while (remaining.Count > 0)
        {
            var candidate = Path.Combine(current, remaining.Dequeue());
            var info = new DirectoryInfo(candidate);
            if (info.Exists && info.LinkTarget is { } target)
            {
                if (++hops > 40)
                {
                    throw new IOException("too many symbolic links in the run directory path");
                }

                var resolved = Path.GetFullPath(target, current);
                var rest = remaining.ToList();
                var resolvedRoot = Path.GetPathRoot(resolved)!;
                current = resolvedRoot;
                remaining = new Queue<string>(resolved[resolvedRoot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Concat(rest));
                continue;
            }

            current = candidate;
        }

        return current;
    }

    /// <summary>Test seams (D01-T04): called at the claim's steps; null in every real run.</summary>
    internal ClaimHooks? Hooks { get; init; }

    /// <summary>
    /// D01-T04 (docs/development/D01-RUN-CLAIM-RACE-PROPOSAL.md §5). The claim has four steps:
    /// <list type="number">
    /// <item><b>Scan</b> the published markers: any unreadable marker, or one naming this manifest, refuses (fail-closed, no
    /// resume). Markers are only ever published complete (step 3), so an empty or partial marker is never a claim in progress:
    /// it is legacy damage or corruption and needs operator reconciliation.</item>
    /// <item><b>Decide</b> with an exclusive create (O_CREAT|O_EXCL) of the run id's claim lock <c>claim-{runId}.lock</c>.
    /// Exactly one claimant creates it. No scanner ever opens a lock file, so a reader's lock can no longer make the only
    /// creator fail after its create (the defect).</item>
    /// <item><b>Publish</b> the marker atomically: the winner writes it to a unique temporary file, flushes it to disk and
    /// moves it into place WITHOUT overwriting. Readers never see an empty or partial marker; a marker of this run id that
    /// already exists (an earlier attempt) is never overwritten.</item>
    /// <item><b>Journal</b>: the journal is created as before. From the moment the marker is published the attempt is
    /// committed: nothing removes it, and a later failure leaves it in place (no resume).</item>
    /// </list>
    /// A failure before the marker is published removes only what this claimant created (its own temporary file and its
    /// own lock), so it never leaves anything that blocks the next claim. A lock whose marker never appeared (a concurrent
    /// claim in progress, or an interrupted one) refuses with its own reason; it is never removed by anyone else.
    /// </summary>
    public RunAttempt? TryClaim(string runId, string manifestSha256, DateTimeOffset now, out string reason)
    {
        // Security review L4: the names below are built from the run id, so it is checked here too (fail-closed, no file).
        if (runId is null || !RunIdShape().IsMatch(runId))
        {
            reason = "the run id is not in the d01-<yyyymmdd>-<4 hex> form: nothing was claimed";
            return null;
        }

        var directory = CanonicalDirectory;
        Directory.CreateDirectory(directory);
        foreach (var existing in Directory.EnumerateFiles(directory, "attempt-*.json"))
        {
            string? priorManifest;
            try
            {
                priorManifest = JsonSerializer.Deserialize<AttemptMarker>(File.ReadAllText(existing))?.ManifestSha256;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                reason = "an earlier attempt marker is unreadable: operator reconciliation required (no resume)";
                return null;
            }

            if (priorManifest is null || priorManifest == manifestSha256)
            {
                reason = "this manifest was already used by an earlier attempt: no resume; reconcile and obtain a new run id and manifest";
                return null;
            }
        }

        var markerPath = Path.Combine(directory, $"attempt-{runId}.json");
        var lockPath = Path.Combine(directory, $"claim-{runId}.lock");
        var token = Guid.NewGuid().ToString("N");
        try
        {
            // Step 2: the only decision. FileShare.Read takes a shared advisory lock at most, and no other process opens
            // this name (claimants fail at O_EXCL before opening it), so nothing can make the creator fail after its create.
            // The lock holds this claimant's token, so its cleanup can never remove another claimant's lock (security L2).
            using var created = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            created.Write(System.Text.Encoding.ASCII.GetBytes(token));
            created.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = File.Exists(markerPath)
                ? "this run id was already claimed by an earlier attempt: no resume"
                : File.Exists(lockPath)
                    ? "this run id is being claimed by a concurrent attempt, or an earlier claim was interrupted before its marker was published: no resume; operator reconciliation required if no other claim is running"
                    : $"the claim lock could not be created ({ex.GetType().Name}): nothing was claimed";
            return null;
        }

        // From here this claimant holds the run id's lock. Until the marker is published it may undo only its own files.
        string? temporary = null;
        try
        {
            Hooks?.AfterLockCreated?.Invoke(lockPath);
            if (File.Exists(markerPath))
            {
                // A marker without a lock: an earlier attempt written before D01-T04 (or by hand). Never overwritten.
                reason = "this run id was already claimed by an earlier attempt: no resume" + Release(lockPath, token, temporary, runId);
                return null;
            }

            temporary = Path.Combine(directory, $".claim-{runId}-{Guid.NewGuid():N}.tmp");
            using (var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(staged, new AttemptMarker(runId, manifestSha256, now));
                staged.Flush(flushToDisk: true);
            }

            Hooks?.BeforePublish?.Invoke(temporary, markerPath);
            switch (Publish(temporary, markerPath, out var detail))
            {
                case Publication.Exists:
                    // A marker appeared under our lock (another claimant after an out-of-protocol lock removal, or a hand-made
                    // file): never overwritten; only this claimant's own files are released.
                    reason = "this run id was already claimed by an earlier attempt: no resume" + Release(lockPath, token, temporary, runId);
                    return null;
                case Publication.Unsupported:
                    reason = $"the run directory cannot publish the marker atomically ({detail}): use a run directory on a filesystem with hard links; nothing was claimed"
                        + Release(lockPath, token, temporary, runId);
                    return null;
            }

            // Published: the marker is committed. The temporary name is only a second link to it; removing it is best effort.
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover second link to the committed marker: harmless (the scan never reads it).
            }

            temporary = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var cleanup = Release(lockPath, token, temporary, runId);
            reason = cleanup.Length == 0
                ? "the claim failed before its marker was published; nothing was claimed and nothing is left behind: the claim may be retried"
                : "the claim failed before its marker was published; nothing was claimed" + cleanup;
            return null;
        }

        // Step 4. The marker is published: the attempt is committed and stays, whatever happens next (no resume).
        Hooks?.AfterPublished?.Invoke(markerPath);
        FileStream journal;
        try
        {
            journal = new FileStream(Path.Combine(directory, $"journal-{runId}.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        catch (IOException)
        {
            reason = "a journal for this run id already exists: no resume";
            return null;
        }

        reason = "claimed";
        return new FileRunAttempt(journal);
    }

    /// <summary>
    /// Removes this claimant's own temporary file and its own lock (only while the lock still holds this claimant's token);
    /// never a marker, a journal or another claimant's file. Best effort (code review m-2): a failed removal never escapes;
    /// it is reported in the reason, and a lock that remains blocks only this run id (fail-closed).
    /// </summary>
    private static string Release(string lockPath, string token, string? temporary, string runId)
    {
        try
        {
            if (temporary is not null)
            {
                File.Delete(temporary);
            }

            if (File.Exists(lockPath) && File.ReadAllText(lockPath) == token)
            {
                File.Delete(lockPath);
            }

            return "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"; cleanup also failed ({ex.GetType().Name}): remove claim-{runId}.lock and any .claim-{runId}-*.tmp manually after reconciliation, only while no harness process is running";
        }
    }

    private enum Publication
    {
        Published,
        Exists,
        Unsupported,
    }

    /// <summary>
    /// Step 3 (security review L1): an explicit hard link on Unix (link(2) never replaces an existing name and has no
    /// fallback), so the marker appears complete or not at all; a filesystem without hard links is refused, never
    /// published non-atomically. On Windows <see cref="File.Move(string, string, bool)"/> without overwrite is atomic.
    /// </summary>
    private static Publication Publish(string temporary, string markerPath, out string detail)
    {
        detail = "";
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Move(temporary, markerPath, overwrite: false);
                return Publication.Published;
            }
            catch (IOException) when (File.Exists(markerPath))
            {
                return Publication.Exists;
            }
        }

        if (UnixLink.Link(temporary, markerPath) == 0)
        {
            return Publication.Published;
        }

        var errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        if (errno == UnixLink.Eexist)
        {
            return Publication.Exists;
        }

        detail = $"link failed, errno {errno.ToString(CultureInfo.InvariantCulture)}";
        return Publication.Unsupported;
    }

    public static JournalTotals Reconcile(string journalPath) => JournalReader.Totals(File.ReadAllLines(journalPath));

    private sealed record AttemptMarker(string RunId, string ManifestSha256, DateTimeOffset ClaimedAt);

    private sealed class FileRunAttempt(FileStream journal) : RunAttempt
    {
        private readonly object _gate = new();

        public override void Reserved(long sequence, OperationCost cost, bool isStopProbe) =>
            Append(new JournalEntry(sequence, "reserve", cost.Class.ToString(), cost.UploadBytes, cost.MaxDownloadBytes, cost.NewStoredObjects,
                cost.NewStoredBytes, cost.EstimatedKmsRequests, isStopProbe, null));

        public override void Adjusted(long sequence, string kind, long storedObjects, long storedBytes, long downloadRefund) =>
            Append(new JournalEntry(sequence, kind, "-", 0, downloadRefund, storedObjects, storedBytes, 0, false, null));

        public override void Stopped(string reason, int inFlightAtStop) =>
            Append(new JournalEntry(0, "stop", "-", 0, 0, 0, 0, 0, false, $"{reason}; in flight at stop: {inFlightAtStop.ToString(CultureInfo.InvariantCulture)}"));

        public override void Complete(BudgetSnapshot final) =>
            Append(new JournalEntry(final.Attempts, "complete", "-", final.UploadedBytes, final.DownloadedBytes, final.StoredObjects, final.StoredBytes,
                final.EstimatedKms, false, null));

        public override void Dispose() => journal.Dispose();

        private void Append(JournalEntry entry)
        {
            var line = JsonSerializer.SerializeToUtf8Bytes(entry);
            lock (_gate)
            {
                journal.Write(line);
                journal.WriteByte((byte)'\n');
                journal.Flush(flushToDisk: true);
            }
        }
    }
}

/// <summary>link(2) for the atomic, never-replacing marker publication on Unix (D01-T04; libc, no package).</summary>
internal static class UnixLink
{
    /// <summary>EEXIST on Linux and macOS.</summary>
    public const int Eexist = 17;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.SafeDirectories)]
    public static extern int Link(string existingPath, string newPath);
}

public static class JournalReader
{
    /// <summary>
    /// Conservative totals with strict validation; anything unreconcilable throws (manual reconciliation required):
    /// <list type="bullet">
    /// <item>reservation sequences strictly increase and never repeat;</item>
    /// <item>each adjustment names an earlier reservation; a reservation is refunded as "not dispatched" at most once,
    /// and then never also released or settled; storage is released at most once and never more than reserved;
    /// a download is settled at most once and never refunds more than reserved;</item>
    /// <item>counters are summed with overflow checks and can never become negative;</item>
    /// <item>a truncated or unparsable FINAL line (process killed mid-write) counts as one more ambiguous PUT-class
    /// reservation; an unparsable line elsewhere is corruption.</item>
    /// </list>
    /// Every reservation counts as sent unless a matching "not-dispatched" entry follows.
    /// </summary>
    public static JournalTotals Totals(IReadOnlyList<string> lines)
    {
        long reservations = 0, put = 0, get = 0, objects = 0, bytes = 0, uploaded = 0, down = 0, kms = 0, notDispatched = 0, control = 0;
        bool truncated = false, completed = false, stopped = false;
        var reserved = new Dictionary<long, JournalEntry>();
        var adjusted = new HashSet<(long, string)>();
        long lastSequence = 0;
        static InvalidDataException Bad(string why) => new($"journal {why}: manual reconciliation required");
        try
        {
            checked
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i]))
                    {
                        continue;
                    }

                    JournalEntry? entry;
                    try
                    {
                        entry = JsonSerializer.Deserialize<JournalEntry>(lines[i]);
                    }
                    catch (JsonException)
                    {
                        entry = null;
                    }

                    if (entry is null || entry.Kind is null)
                    {
                        if (lines.Skip(i + 1).Any(l => !string.IsNullOrWhiteSpace(l)))
                        {
                            throw Bad("is corrupt before its last line");
                        }

                        truncated = true;
                        reservations++;
                        put++;
                        continue;
                    }

                    if (entry.UploadBytes < 0 || entry.MaxDownloadBytes < 0 || entry.StoredObjects < 0 || entry.StoredBytes < 0 || entry.EstimatedKms < 0)
                    {
                        throw Bad("contains a negative amount");
                    }

                    switch (entry.Kind)
                    {
                        case "reserve":
                            if (entry.Sequence <= lastSequence || reserved.ContainsKey(entry.Sequence))
                            {
                                throw Bad("contains a duplicate or out-of-order reservation sequence");
                            }

                            lastSequence = entry.Sequence;
                            reserved[entry.Sequence] = entry;
                            reservations++;
                            put += entry.Class is "PutClass" or "ListClass" ? 1 : 0;
                            get += entry.Class == "GetClass" ? 1 : 0;
                            control += entry.Class == "ControlPlane" ? 1 : 0;
                            objects += entry.StoredObjects;
                            bytes += entry.StoredBytes;
                            uploaded += entry.UploadBytes;
                            down += entry.MaxDownloadBytes;
                            kms += entry.EstimatedKms;
                            break;
                        case "not-dispatched" or "storage-released" or "download-settled":
                        {
                            if (!reserved.TryGetValue(entry.Sequence, out var r))
                            {
                                throw Bad("adjusts an unknown reservation");
                            }

                            if (adjusted.Contains((entry.Sequence, "not-dispatched")) || !adjusted.Add((entry.Sequence, entry.Kind))
                                || (entry.Kind == "not-dispatched" && adjusted.Count(a => a.Item1 == entry.Sequence) > 1))
                            {
                                throw Bad("adjusts a reservation twice or after it was refunded");
                            }

                            if (entry.Kind == "not-dispatched")
                            {
                                notDispatched++;
                                put -= r.Class is "PutClass" or "ListClass" ? 1 : 0;
                                get -= r.Class == "GetClass" ? 1 : 0;
                                control -= r.Class == "ControlPlane" ? 1 : 0;
                                objects -= r.StoredObjects;
                                bytes -= r.StoredBytes;
                                uploaded -= r.UploadBytes;
                                down -= r.MaxDownloadBytes;
                                kms -= r.EstimatedKms;
                            }
                            else if (entry.Kind == "storage-released")
                            {
                                if (entry.StoredObjects > r.StoredObjects || entry.StoredBytes > r.StoredBytes)
                                {
                                    throw Bad("releases more storage than was reserved");
                                }

                                objects -= entry.StoredObjects;
                                bytes -= entry.StoredBytes;
                            }
                            else
                            {
                                if (entry.MaxDownloadBytes > r.MaxDownloadBytes)
                                {
                                    throw Bad("refunds more download bytes than were reserved");
                                }

                                down -= entry.MaxDownloadBytes;
                            }

                            break;
                        }

                        case "stop":
                            stopped = true;
                            break;
                        case "complete":
                            completed = true;
                            break;
                        default:
                            throw Bad("contains an unrecognized entry");
                    }
                }
            }
        }
        catch (OverflowException)
        {
            throw Bad("totals overflow");
        }

        if (new[] { put, get, objects, bytes, uploaded, down, kms, control }.Any(v => v < 0))
        {
            throw Bad("totals are inconsistent (negative)");
        }

        return new JournalTotals(reservations, put, get, objects, bytes, uploaded, down, kms, notDispatched, truncated, completed, stopped, control);
    }
}
