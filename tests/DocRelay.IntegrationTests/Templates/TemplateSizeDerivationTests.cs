using System.Globalization;
using System.Net;
using System.Text;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// SMAX-1 (owner closeout, decision C): the S_max candidate is derived from the largest legitimate stored representation.
/// The codec's limits (RequirementFieldRules: key 80 ASCII, label and option label 160, help text 2000, option value 80
/// code points, after NFC; at most 100 fields and 100 options; option labels and values forbid control characters, so
/// jsonb's text output never needs more than 4 bytes for a code point) make 100 single_choice fields with 100 options of
/// 4-byte text the largest S: per field 98 833 (config::text) + 80 + 640 + 8 000 + 13 + 64 = 107 630 bytes, 10 763 000 in
/// all. That body is within C-9, is accepted, stores at exactly that S, stays below the 11 MiB candidate and reads back
/// (no legitimate template becomes a stored fault). Emitted (wire) bytes are reported beside S.
/// </summary>
public sealed class TemplateSizeDerivationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private const long Candidate = 11 * MiB;
    private TemplateTestKit kit = null!;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplateSizeDerivationTests), new Dictionary<string, string?>
    {
        // The 1 GiB verification candidate (owner decision A; test use, not a default).
        ["Admission:Pools:templates:BudgetBytes"] = (480 * MiB).ToString(CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:LargestReservationBytes"] = (80 * MiB).ToString(CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:PrincipalBytes"] = (96 * MiB).ToString(CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:PrincipalUnattributedBytes"] = (96 * MiB).ToString(CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:WorkspaceBytes"] = (192 * MiB).ToString(CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:UnattributedBytes"] = (192 * MiB).ToString(CultureInfo.InvariantCulture),
        ["Templates:Admission:WriteK"] = "7.5",
        ["Templates:Admission:WriteC"] = MiB.ToString(CultureInfo.InvariantCulture),
        ["Templates:Admission:ReadK"] = "4",
        ["Templates:Admission:ReadC"] = MiB.ToString(CultureInfo.InvariantCulture),
        ["Templates:Admission:MaxReservationBytes"] = (80 * MiB).ToString(CultureInfo.InvariantCulture),
        ["Templates:Admission:MaxVersionBytes"] = Candidate.ToString(CultureInfo.InvariantCulture),
    });

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The largest legitimate fields body: every member at its code-point limit in 4-byte characters (unique where it matters).</summary>
    internal static byte[] MaximalBody()
    {
        static string Astral(int first, int count)
        {
            var b = new StringBuilder(count * 2);
            b.Append(char.ConvertFromUtf32(first));
            for (var i = 1; i < count; i++)
            {
                b.Append(char.ConvertFromUtf32(0x1F600));
            }

            return b.ToString();
        }

        static string J(string s) => "\"" + s + "\""; // raw UTF-8: these strings hold no character JSON requires to escape
        var json = new StringBuilder("{\"fields\":[");
        for (var f = 0; f < 100; f++)
        {
            if (f > 0)
            {
                json.Append(',');
            }

            json.Append("{\"fieldKey\":").Append(J("k" + f.ToString("D2", CultureInfo.InvariantCulture) + new string('a', 77)))
                .Append(",\"label\":").Append(J(Astral(0x1F300 + f, 160)))
                .Append(",\"helpText\":").Append(J(Astral(0x1F300 + f, 2000)))
                .Append(",\"isRequired\":true,\"position\":").Append(f.ToString(CultureInfo.InvariantCulture))
                .Append(",\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[");
            for (var o = 0; o < 100; o++)
            {
                if (o > 0)
                {
                    json.Append(',');
                }

                json.Append("{\"value\":").Append(J(Astral(0x1F300 + o, 80))).Append(",\"label\":").Append(J(Astral(0x1F300 + o, 160))).Append('}');
            }

            json.Append("]}}");
        }

        return Encoding.UTF8.GetBytes(json.Append("]}").ToString());
    }

    [Fact]
    public async Task SMAX_1_the_largest_legitimate_version_is_accepted_stored_below_the_candidate_and_read_back()
    {
        var body = MaximalBody();
        Assert.True(body.Length <= 16 * MiB, $"the maximal body is {body.Length} bytes: beyond C-9");
        var (id, _) = await kit.TemplateAsync("Maximal", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        using (var replaced = await kit.ReplaceAsync(kit.Owner.Browser, id, Encoding.UTF8.GetString(body), draftTag))
        {
            Assert.True(replaced.StatusCode == HttpStatusCode.OK, $"{(int)replaced.StatusCode}: {await replaced.Content.ReadAsStringAsync(Ct)}");
        }

        var s = await Admin.ScalarAsync<long>(kit.Db, """
            SELECT sum(octet_length(config::text) + octet_length(field_key) + octet_length(label) + coalesce(octet_length(help_text), 0) + octet_length(type) + 64)
            FROM templates.template_fields WHERE template_version_id = $1
            """, draftId);
        Assert.Equal(10_763_000L, s); // the analytic maximum (class summary)
        Assert.True(s <= Candidate, $"S {s} exceeds the candidate S_max {Candidate}");

        using var read = await kit.GetDraftAsync(kit.Owner.Browser, id);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var emitted = (await read.Content.ReadAsByteArrayAsync(Ct)).LongLength;
        TestContext.Current.SendDiagnosticMessage($"SMAX-1: body {body.Length} bytes, S {s} bytes, emitted {emitted} bytes, S_max candidate {Candidate}");
        if (Environment.GetEnvironmentVariable("T02_CALIBRATION_PATH") is { Length: > 0 } evidence)
        {
            await File.AppendAllTextAsync(evidence, System.Text.Json.JsonSerializer.Serialize(new { row = "SMAX-1", body = body.Length, s, emitted, candidate = Candidate }) + "\n", Ct);
        }
        Assert.True(emitted <= s, $"emitted {emitted} > S {s}");
    }
}
