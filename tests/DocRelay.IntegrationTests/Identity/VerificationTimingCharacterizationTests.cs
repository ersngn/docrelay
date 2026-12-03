using System.Diagnostics;
using System.Globalization;
using System.Text;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.Register;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.IntegrationTests.Database;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// CR-I01-07: a bounded, synthetic timing characterization of Register and ResendVerification across account states
/// (in-process handlers, local PostgreSQL). It asserts only the functional equivalence of the responses; timings are
/// noisy and environment-dependent, so no threshold is enforced and no constant-time property is claimed. Set
/// <c>DOCRELAY_TIMING_REPORT</c> to a file path to record the medians (evidence for owner review).
/// </summary>
public sealed class VerificationTimingCharacterizationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int Samples = 15;

    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(VerificationTimingCharacterizationTests));
        _h = IdentityHarness.Create(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private static string NewEmail() => $"timing-{Guid.NewGuid():N}@example.test";

    [Fact]
    public async Task Register_and_resend_answer_identically_in_every_account_state_and_timings_are_recorded()
    {
        var capped = NewEmail();
        Assert.True((await _h.RegisterAsync(capped)).IsSuccess);
        for (var i = 0; i < 2; i++)
        {
            _h.Time.Advance(TimeSpan.FromSeconds(60));
            Assert.True((await _h.ResendAsync(capped)).IsSuccess);
        }

        var pending = new List<string>();
        var confirmed = new List<string>();
        for (var i = 0; i < Samples; i++)
        {
            pending.Add(NewEmail());
            Assert.True((await _h.RegisterAsync(pending[^1])).IsSuccess);
            confirmed.Add(NewEmail());
            Assert.True((await _h.RegisterAsync(confirmed[^1])).IsSuccess);
            Assert.True((await _h.VerifyAsync((await _h.QueuedTokensAsync(confirmed[^1])).Single())).IsSuccess);
        }

        _h.Time.Advance(TimeSpan.FromSeconds(61)); // pending accounts are now outside the cooldown, capped is still capped
        await _h.RegisterAsync(NewEmail()); // warm-up

        // Interleaved, so drift affects every case alike. Issuing cases: a new email (register) and an eligible pending
        // account (resend). All others issue nothing.
        var cases = new (string Name, Func<int, Task<DocRelay.BuildingBlocks.Application.Results.Result<Acknowledgement>>> Run)[]
        {
            ("register: new email (issues)", _ => _h.RegisterAsync(NewEmail())),
            ("register: pending, valid token", i => _h.RegisterAsync(pending[i])),
            ("register: confirmed", i => _h.RegisterAsync(confirmed[i])),
            ("resend: unknown email", _ => _h.ResendAsync(NewEmail())),
            ("resend: pending, eligible (issues)", i => _h.ResendAsync(pending[i])),
            ("resend: pending, capped", _ => _h.ResendAsync(capped)),
            ("resend: confirmed", i => _h.ResendAsync(confirmed[i])),
        };
        var timings = cases.Select(_ => new List<double>()).ToArray();
        for (var i = 0; i < Samples; i++)
        {
            for (var c = 0; c < cases.Length; c++)
            {
                var watch = Stopwatch.StartNew();
                var result = await cases[c].Run(i);
                timings[c].Add(watch.Elapsed.TotalMilliseconds);
                Assert.Same(Acknowledgement.Instance, result.Value); // the only asserted property: the same answer
            }
        }

        if (Environment.GetEnvironmentVariable("DOCRELAY_TIMING_REPORT") is { Length: > 0 } path)
        {
            var report = new StringBuilder("| Case | Median ms | Min ms | Max ms |\n|---|---|---|---|\n");
            for (var c = 0; c < cases.Length; c++)
            {
                var sorted = timings[c].Order().ToList();
                report.Append(CultureInfo.InvariantCulture, $"| {cases[c].Name} | {sorted[sorted.Count / 2]:F2} | {sorted[0]:F2} | {sorted[^1]:F2} |\n");
            }

            await File.WriteAllTextAsync(path, report.ToString(), TestContext.Current.CancellationToken);
        }
    }
}
