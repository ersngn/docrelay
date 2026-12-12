using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;

namespace DocRelay.UnitTests.Templates.Golden;

public sealed record GoldenProblem(string Class, string Path, string Code);

public sealed record GoldenField(string Type, int Version, string Config, string Field);

/// <summary>
/// Everything the retired DT-1 compared for one ParseList outcome: success, truncation, every problem (class, path,
/// code) in order, and every field's type, config version and canonical config and field bytes.
/// </summary>
public sealed record GoldenView(bool Succeeded, bool Truncated, IReadOnlyList<GoldenProblem> Problems, IReadOnlyList<GoldenField> Fields)
{
    public static GoldenView Of(RequirementFieldListOutcome outcome) => new(
        outcome.Succeeded,
        outcome.Truncated,
        [.. outcome.Problems.Select(static p => new GoldenProblem(p.Class.ToString(), p.Path, p.Code))],
        [.. outcome.Fields.Select(static f => new GoldenField(f.TypeWireValue, f.ConfigVersion, f.CanonicalConfigJson, f.CanonicalFieldJson))]);

    /// <summary>Unambiguous, length-prefixed encoding of the whole outcome (the digest input).</summary>
    public string Encode()
    {
        var b = new StringBuilder();
        b.Append(Succeeded ? 'S' : 's').Append(Truncated ? 'T' : 't');
        foreach (var p in Problems)
        {
            b.Append('P');
            Put(b, p.Class);
            Put(b, p.Path);
            Put(b, p.Code);
        }

        foreach (var f in Fields)
        {
            b.Append('F');
            Put(b, f.Type);
            Put(b, f.Version.ToString(CultureInfo.InvariantCulture));
            Put(b, f.Config);
            Put(b, f.Field);
        }

        return b.ToString();
    }

    /// <summary>
    /// The readable form stored per case: success, truncation and every problem in clear; each field's type and version,
    /// plus its canonical config and field bytes in full for the full-text groups (otherwise those bytes are covered by
    /// the case digest only).
    /// </summary>
    public JsonObject ToClear(bool fullText) => new()
    {
        ["s"] = Succeeded,
        ["t"] = Truncated,
        ["p"] = new JsonArray([.. Problems.Select(static p => (JsonNode)new JsonArray(p.Class, p.Path, p.Code))]),
        ["f"] = new JsonArray([.. Fields.Select(f => fullText ? (JsonNode)new JsonArray(f.Type, f.Version, f.Config, f.Field) : new JsonArray(f.Type, f.Version))]),
    };

    private static void Put(StringBuilder b, string s) => b.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s);
}

/// <summary>Shared golden-corpus rules (format 1). Digests are SHA-256 over UTF-16LE text, so any string survives exactly.</summary>
public static class Golden
{
    public const int Format = 1;

    public static readonly string[] Groups = ["fixtures", "parity", "mutations", "maximal"];

    public static string Short(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.Unicode.GetBytes(text)))[..32];

    /// <summary>Full canonical text is kept for the fixtures and the parity corpus; the others rely on the case digest.</summary>
    public static bool FullText(string group) => group is "fixtures" or "parity";

    /// <summary>Cases per file (each file stays under the repository's 2 MB scan limit).</summary>
    public const int CasesPerFile = 10_000;

    /// <summary>One digest over every input of a group, in order (detects any drift in a contract file or the generator).</summary>
    public static string InputDigest(IEnumerable<CorpusCase> cases) =>
        Short(string.Concat(cases.Select(static c => c.Id.Length.ToString(CultureInfo.InvariantCulture) + ":" + c.Id + c.Input.Length.ToString(CultureInfo.InvariantCulture) + ":" + c.Input)));

    public static string FileName(string group, int part, int parts) => parts == 1 ? $"golden-{group}.jsonl" : $"golden-{group}-{part}.jsonl";

    public static IEnumerable<(int Cap, string Prefix)> Combinations(bool all) =>
        all ? RequirementFieldCorpus.Caps.SelectMany(static c => RequirementFieldCorpus.Prefixes.Select(p => (c, p))) : [(10, "fields")];

    public static (int Cap, string Prefix) Shown(bool all) => all ? (100, "fields") : (10, "fields");

    /// <summary>One digest over the outcomes of every cap/prefix combination of a case, in a fixed order.</summary>
    public static string CombinedDigest(Func<int, string, GoldenView> run, bool all)
    {
        var b = new StringBuilder();
        foreach (var (cap, prefix) in Combinations(all))
        {
            b.Append(cap.ToString(CultureInfo.InvariantCulture)).Append('|').Append(prefix.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(prefix)
                .Append('|').Append(run(cap, prefix).Encode()).Append('\n');
        }

        return Short(b.ToString());
    }

    /// <summary>
    /// The inputs of a group. Fixtures and parity use the exact inputs frozen beside the golden files (their digest equals
    /// the one recorded by the reference generation), so later legitimate edits of the shared contract files, or a change
    /// in JSON re-serialization, cannot invalidate the golden expectations (final review m-3). The mutations and maximal
    /// bodies are generated in code, guarded by the same input digest. Expectations are never regenerated from production
    /// code: regeneration needs the frozen reference (check out b47fa43).
    /// </summary>
    public static IEnumerable<CorpusCase> Cases(string group) => group switch
    {
        "fixtures" or "parity" => Frozen(group),
        "mutations" => RequirementFieldCorpus.Mutations(),
        "maximal" => RequirementFieldCorpus.MaximalBodies(),
        _ => throw new ArgumentOutOfRangeException(nameof(group), group, null),
    };

    private static List<CorpusCase> Frozen(string group)
    {
        var single = Path.Combine(Directory(), $"golden-{group}-inputs.jsonl");
        var files = File.Exists(single)
            ? [single]
            : System.IO.Directory.GetFiles(Directory(), $"golden-{group}-inputs-*.jsonl").Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"no frozen inputs for {group}");
        }

        var cases = new List<CorpusCase>();
        for (var part = 1; part <= files.Count; part++)
        {
            var path = files.Count == 1 ? files[0] : Path.Combine(Directory(), $"golden-{group}-inputs-{part}.jsonl");
            var lines = File.ReadAllLines(path);
            var header = JsonNode.Parse(lines[0])!;
            if (header["group"]!.GetValue<string>() != group + "-inputs" || header["part"]!.GetValue<int>() != part || header["parts"]!.GetValue<int>() != files.Count)
            {
                throw new InvalidOperationException($"unexpected frozen-input header in {path}");
            }

            cases.AddRange(lines.Skip(1).Where(static l => l.Length > 0).Select(l => JsonNode.Parse(l)!)
                .Select(n => new CorpusCase(group, n["id"]!.GetValue<string>(), n["input"]!.GetValue<string>(), true)));
        }

        return cases;
    }

    public static string Directory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "tests", "contracts", "requirement-fields", "golden");
    }
}
