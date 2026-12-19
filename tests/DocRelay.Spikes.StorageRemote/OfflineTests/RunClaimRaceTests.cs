using DocRelay.Spikes.StorageRemote.Execution;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>
/// D01-T04 deterministic regression tests for the run-claim race (docs/development/D01-RUN-CLAIM-RACE-PROPOSAL.md §6).
/// The seams of <see cref="FileRunStore"/> inject a failure right after the exclusive create, a failure before publication,
/// a reader holding a file open while the creator finishes, and a concurrent claimant in the middle of a claim. The
/// exactly-one-winner test supplements them and is never the only evidence. Offline only: local temporary directories, no
/// AWS request, synthetic ids.
/// </summary>
public sealed class RunClaimRaceTests
{
    private const string Manifest = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string OtherManifest = "2222222222222222222222222222222222222222222222222222222222222222";
    private const string OtherRunId = "d01-20270116-ef56";

    private static string TempDirectory() => Directory.CreateTempSubdirectory("docrelay-runclaim-").FullName;

    private static string[] Files(string dir) => Directory.EnumerateFiles(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    [Fact]
    public void A_failure_right_after_the_exclusive_create_leaves_nothing_that_blocks_the_next_claim()
    {
        var dir = TempDirectory();
        try
        {
            var failing = new FileRunStore(dir) { Hooks = new ClaimHooks(AfterLockCreated: _ => throw new IOException("injected after the exclusive create")) };
            Assert.Null(failing.TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("failed before its marker was published", reason, StringComparison.Ordinal);
            Assert.DoesNotContain("unreadable", reason, StringComparison.Ordinal);
            Assert.Empty(Files(dir)); // no lock, no marker, no temporary file

            using var next = new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var nextReason);
            Assert.NotNull(next);
            Assert.Equal("claimed", nextReason);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_failure_before_publication_removes_only_the_claimants_own_files_and_the_next_claim_succeeds()
    {
        var dir = TempDirectory();
        try
        {
            // Another run's committed attempt is present and must stay byte-identical.
            using (var other = new FileRunStore(dir).TryClaim(OtherRunId, OtherManifest, Synthetic.Now, out _))
            {
                Assert.NotNull(other);
            }

            var before = Files(dir).ToDictionary(f => f, f => File.ReadAllBytes(Path.Combine(dir, f)));
            var failing = new FileRunStore(dir) { Hooks = new ClaimHooks(BeforePublish: (_, _) => throw new IOException("injected before publication")) };
            Assert.Null(failing.TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("nothing was claimed and nothing is left behind", reason, StringComparison.Ordinal);
            Assert.Equal(before.Keys, Files(dir));
            Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(Path.Combine(dir, f.Key))));

            using var next = new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out _);
            Assert.NotNull(next);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void A_cleanup_that_also_fails_is_reported_in_the_reason_and_never_escapes()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the read-only directory below is a Unix permission
        }

        var dir = TempDirectory();
        try
        {
            // The claim fails before publication, and its cleanup cannot remove anything (the directory became read-only).
            var failing = new FileRunStore(dir)
            {
                Hooks = new ClaimHooks(BeforePublish: (_, _) =>
                {
                    File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    throw new IOException("injected before publication");
                }),
            };
            Assert.Null(failing.TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("cleanup also failed", reason, StringComparison.Ordinal);
            Assert.Contains($"claim-{Synthetic.RunId}.lock", reason, StringComparison.Ordinal);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // Fail-closed: the lock that stayed keeps this run id refused; nothing was published.
            Assert.False(File.Exists(Path.Combine(dir, $"attempt-{Synthetic.RunId}.json")));
            Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var again));
            Assert.Contains("interrupted before its marker was published", again, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_reader_holding_the_lock_or_the_marker_open_cannot_affect_the_later_steps_and_the_creator_wins_exactly_once()
    {
        var dir = TempDirectory();
        var held = new List<FileStream>();
        try
        {
            // Not the defect's exact moment (inside the creator's FileStream constructor, which no hook can reach; code review
            // m-1): readers holding the lock file and the published marker open must not affect the later steps. The defect's
            // window is closed structurally (the next test) and by the exactly-one-winner test.
            var store = new FileRunStore(dir)
            {
                Hooks = new ClaimHooks(
                    AfterLockCreated: path => held.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)),
                    AfterPublished: path => held.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))),
            };
            using var winner = store.TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason);
            Assert.NotNull(winner);
            Assert.Equal("claimed", reason);
            Assert.Equal(2, held.Count);

            Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var again));
            Assert.Contains("no resume", again, StringComparison.Ordinal);
            Assert.DoesNotContain("unreadable", again, StringComparison.Ordinal);
        }
        finally
        {
            held.ForEach(static s => s.Dispose());
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_scan_never_opens_a_claim_lock_or_a_staged_marker()
    {
        var dir = TempDirectory();
        try
        {
            // The defect needed a scanner to open the creator's file. The scan's glob must never match the claim's own files.
            File.WriteAllBytes(Path.Combine(dir, $"claim-{Synthetic.RunId}.lock"), []);
            File.WriteAllBytes(Path.Combine(dir, $".claim-{Synthetic.RunId}-0123456789abcdef0123456789abcdef.tmp"), []);
            File.WriteAllBytes(Path.Combine(dir, $"attempt-{OtherRunId}.json"), []);
            Assert.Equal([$"attempt-{OtherRunId}.json"], Directory.EnumerateFiles(dir, "attempt-*.json").Select(Path.GetFileName));
            var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Execution", "RunStore.cs"));
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(source, "EnumerateFiles\\("));
            Assert.Contains("EnumerateFiles(directory, \"attempt-*.json\")", source, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_claimant_never_removes_another_claimants_lock_even_after_an_out_of_protocol_lock_removal()
    {
        var dir = TempDirectory();
        try
        {
            // Security review L2: the first claimant's lock is removed out of protocol (an operator, while it is still live);
            // a second claimant then claims and publishes. The first must be refused and must leave the second's lock alone.
            RunAttempt? second = null;
            var lockPath = Path.Combine(dir, $"claim-{Synthetic.RunId}.lock");
            var first = new FileRunStore(dir)
            {
                Hooks = new ClaimHooks(BeforePublish: (_, _) =>
                {
                    File.Delete(lockPath);
                    second = new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out _);
                }),
            };
            Assert.Null(first.TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("already claimed by an earlier attempt", reason, StringComparison.Ordinal);
            Assert.NotNull(second); // exactly one claim
            second!.Dispose();
            Assert.True(File.Exists(lockPath)); // the second claimant's lock survived the first one's cleanup
            Assert.Equal([$"attempt-{Synthetic.RunId}.json", $"claim-{Synthetic.RunId}.lock", $"journal-{Synthetic.RunId}.jsonl"], Files(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("../d01-20270115-ab12")]
    [InlineData("d01-20270115-ab12\n")]
    [InlineData("d01-20270115-AB12")]
    [InlineData("")]
    public void A_run_id_outside_its_shape_is_refused_before_any_file_is_created(string runId)
    {
        var dir = TempDirectory();
        try
        {
            Assert.Null(new FileRunStore(dir).TryClaim(runId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("not in the d01-<yyyymmdd>-<4 hex> form", reason, StringComparison.Ordinal);
            Assert.Empty(Files(dir));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(dir)!, "d01-*"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_concurrent_claim_in_progress_refuses_the_same_run_id_with_its_own_reason_and_never_blocks_another_run()
    {
        var dir = TempDirectory();
        try
        {
            string? sameRunReason = null;
            RunAttempt? otherRun = null;
            string? otherRunReason = null;
            var store = new FileRunStore(dir)
            {
                Hooks = new ClaimHooks(BeforePublish: (_, _) =>
                {
                    // In the middle of the claim (lock held, marker not yet published): a second claimant of the same run id,
                    // and one of another run id. Neither may see an empty or partial marker.
                    Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out sameRunReason));
                    otherRun = new FileRunStore(dir).TryClaim(OtherRunId, OtherManifest, Synthetic.Now, out otherRunReason);
                }),
            };
            using var winner = store.TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason);
            Assert.NotNull(winner);
            Assert.Contains("being claimed by a concurrent attempt", sameRunReason, StringComparison.Ordinal);
            Assert.NotNull(otherRun);
            Assert.Equal("claimed", otherRunReason);
            otherRun!.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void An_interrupted_claim_refuses_its_run_id_without_being_removed_and_never_reads_as_unreadable()
    {
        var dir = TempDirectory();
        try
        {
            // A process killed after its exclusive create: the lock exists, its marker never appeared.
            var lockPath = Path.Combine(dir, $"claim-{Synthetic.RunId}.lock");
            File.WriteAllBytes(lockPath, []);

            Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("interrupted before its marker was published", reason, StringComparison.Ordinal);
            Assert.DoesNotContain("unreadable", reason, StringComparison.Ordinal);
            Assert.True(File.Exists(lockPath)); // never removed by another claimant

            using var other = new FileRunStore(dir).TryClaim(OtherRunId, OtherManifest, Synthetic.Now, out var otherReason);
            Assert.NotNull(other); // another run id is not blocked
            Assert.Equal("claimed", otherReason);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void An_earlier_marker_of_the_same_run_id_is_never_overwritten()
    {
        var dir = TempDirectory();
        try
        {
            // A marker written without a lock (before D01-T04, or by hand) for this run id with another manifest.
            var markerPath = Path.Combine(dir, $"attempt-{Synthetic.RunId}.json");
            File.WriteAllText(markerPath, $"{{\"RunId\":\"{Synthetic.RunId}\",\"ManifestSha256\":\"{OtherManifest}\",\"ClaimedAt\":\"2027-01-14T10:00:00+00:00\"}}");
            var before = File.ReadAllBytes(markerPath);

            Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("already claimed by an earlier attempt", reason, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(markerPath));
            Assert.Equal([$"attempt-{Synthetic.RunId}.json"], Files(dir)); // this claimant's own lock was released, nothing else changed
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_committed_attempt_stays_when_a_later_step_fails_and_the_run_id_is_never_resumed()
    {
        var dir = TempDirectory();
        try
        {
            // A journal already present (an earlier crash): the marker is published, then the journal step refuses.
            File.WriteAllText(Path.Combine(dir, $"journal-{Synthetic.RunId}.jsonl"), "");
            Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var reason));
            Assert.Contains("a journal for this run id already exists", reason, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(dir, $"attempt-{Synthetic.RunId}.json"))); // committed: never removed
            Assert.True(File.Exists(Path.Combine(dir, $"claim-{Synthetic.RunId}.lock")));

            Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out var again));
            Assert.Contains("no resume", again, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Exactly_one_of_sixteen_parallel_claimants_wins_in_every_one_of_five_hundred_rounds()
    {
        const int Claimants = 16;
        const int Rounds = 500;
        var root = TempDirectory();
        try
        {
            for (var round = 0; round < Rounds; round++)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, round.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
                var claims = new RunAttempt?[Claimants];
                var reasons = new string?[Claimants];
                var errors = new Exception?[Claimants];
                using var start = new Barrier(Claimants);
                var threads = Enumerable.Range(0, Claimants).Select(i => new Thread(() =>
                {
                    try
                    {
                        start.SignalAndWait();
                        claims[i] = new FileRunStore(dir).TryClaim(Synthetic.RunId, Manifest, Synthetic.Now, out reasons[i]);
                    }
                    catch (Exception ex)
                    {
                        errors[i] = ex; // reported below instead of taking the test host down (code review n-1)
                    }
                })).ToList();
                threads.ForEach(static t => t.Start());
                threads.ForEach(static t => t.Join());
                try
                {
                    Assert.DoesNotContain(errors, static e => e is not null);
                    Assert.True(claims.Count(static c => c is not null) == 1, $"round {round}: {claims.Count(static c => c is not null)} winners");
                    Assert.DoesNotContain(reasons, static r => r is not null && r.Contains("unreadable", StringComparison.Ordinal));
                    Assert.DoesNotContain(Files(dir), static f => f.EndsWith(".tmp", StringComparison.Ordinal));
                }
                finally
                {
                    foreach (var claim in claims)
                    {
                        claim?.Dispose();
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
