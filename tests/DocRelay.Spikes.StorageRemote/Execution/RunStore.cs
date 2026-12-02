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
    long MaxDownloadedBytes, long EstimatedKms, long NotDispatched, bool TruncatedTail, bool Completed, bool Stopped);

/// <summary>File-based store in the operator's run directory (outside the repository).</summary>
public sealed class FileRunStore(string directory) : IRunStore
{
    public RunAttempt? TryClaim(string runId, string manifestSha256, DateTimeOffset now, out string reason)
    {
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
    /// Conservative totals: every reservation counts as sent unless a matching "not-dispatched" entry follows;
    /// storage releases and download settlements reduce only what they name. A truncated or unparsable FINAL line
    /// (process killed mid-write) counts as one more ambiguous PUT-class reservation; an unparsable line elsewhere
    /// makes the journal unreconcilable.
    /// </summary>
    public static JournalTotals Totals(IReadOnlyList<string> lines)
    {
        long reservations = 0, put = 0, get = 0, objects = 0, bytes = 0, uploaded = 0, down = 0, kms = 0, notDispatched = 0;
        bool truncated = false, completed = false, stopped = false;
        var reserved = new Dictionary<long, JournalEntry>();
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

            if (entry is null)
            {
                if (i != lines.Count - 1)
                {
                    throw new InvalidDataException("journal is corrupt before its last line: manual reconciliation required");
                }

                truncated = true;
                reservations++;
                put++;
                continue;
            }

            switch (entry.Kind)
            {
                case "reserve":
                    reserved[entry.Sequence] = entry;
                    reservations++;
                    put += entry.Class is "PutClass" or "ListClass" ? 1 : 0;
                    get += entry.Class == "GetClass" ? 1 : 0;
                    objects += entry.StoredObjects;
                    bytes += entry.StoredBytes;
                    uploaded += entry.UploadBytes;
                    down += entry.MaxDownloadBytes;
                    kms += entry.EstimatedKms;
                    break;
                case "not-dispatched" when reserved.TryGetValue(entry.Sequence, out var r):
                    notDispatched++;
                    put -= r.Class is "PutClass" or "ListClass" ? 1 : 0;
                    get -= r.Class == "GetClass" ? 1 : 0;
                    objects -= r.StoredObjects;
                    bytes -= r.StoredBytes;
                    uploaded -= r.UploadBytes;
                    down -= r.MaxDownloadBytes;
                    kms -= r.EstimatedKms;
                    break;
                case "storage-released" when reserved.ContainsKey(entry.Sequence):
                    objects -= entry.StoredObjects;
                    bytes -= entry.StoredBytes;
                    break;
                case "download-settled" when reserved.ContainsKey(entry.Sequence):
                    down -= entry.MaxDownloadBytes;
                    break;
                case "stop":
                    stopped = true;
                    break;
                case "complete":
                    completed = true;
                    break;
                default:
                    throw new InvalidDataException("journal contains an unrecognized or unmatched entry: manual reconciliation required");
            }
        }

        if (new[] { put, get, objects, bytes, uploaded, down, kms }.Any(v => v < 0))
        {
            throw new InvalidDataException("journal totals are inconsistent (negative): manual reconciliation required");
        }

        return new JournalTotals(reservations, put, get, objects, bytes, uploaded, down, kms, notDispatched, truncated, completed, stopped);
    }
}
