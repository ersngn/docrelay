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

/// <summary>File-based store in the operator's run directory (outside the repository).</summary>
public sealed class FileRunStore(string directory) : IRunStore
{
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

    public RunAttempt? TryClaim(string runId, string manifestSha256, DateTimeOffset now, out string reason)
    {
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
        FileStream marker;
        try
        {
            marker = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            reason = "this run id was already claimed by an earlier or concurrent attempt: no resume";
            return null;
        }

        using (marker)
        {
            JsonSerializer.Serialize(marker, new AttemptMarker(runId, manifestSha256, now));
            marker.Flush(flushToDisk: true);
        }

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
