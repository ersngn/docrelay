using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DocRelay.Templates.MemoryCharacterization;

/// <summary>Synthetic request bodies (the envelope) and the fields slice the codec receives.</summary>
internal static class Workloads
{
    public static readonly string[] Names =
    [
        "ascii-compact", "fourbyte-compact", "bmp-escaped", "near-budget-padded", "normal-5-fields", "late-failure",
        "many-problems", "nfc-expansion", "escaped-strings", "duplicate-members", "malformed-late",
        "edge-w", "crlf-help", "unknown-members", "repeated-known", "late-problems-100-fields",
    ];

    public static byte[] Build(string name) => name switch
    {
        "ascii-compact" => Maximal("a", escaped: false),
        "fourbyte-compact" => Maximal("\U0001F600", escaped: false),
        "bmp-escaped" => Maximal("\u015f", escaped: true),
        "near-budget-padded" => Padded(Maximal("a", escaped: false), 16_777_216 - 64),
        "normal-5-fields" => Normal(),
        "late-failure" => Replace(Maximal("a", escaped: false), "\"position\":99,", "\"position\":100,"),
        "many-problems" => ManyProblems(),
        "nfc-expansion" => Maximal("\u0958", escaped: false, labelUnits: 80, optionLabelUnits: 70),
        "escaped-strings" => Maximal("\u015f", escaped: true, helpTextUnits: 2000),
        "duplicate-members" => Replace(Maximal("a", escaped: false), "\"isRequired\":true,", "\"isRequired\":true,\"isRequired\":true,"),
        "malformed-late" => Truncate(Maximal("a", escaped: false)),
        // Architect review MAJOR-6: workloads that exercise trimming and the structural classification.
        "edge-w" => EdgeW(),
        "crlf-help" => CrLfHelp(),
        "unknown-members" => ManyMembers(unknown: true),
        "repeated-known" => ManyMembers(unknown: false),
        // Confirmation review m6: one problem in each of 100 near-maximal fields (the cap decides how many fields are read).
        "late-problems-100-fields" => Replace(Maximal("a", escaped: false), "\"isRequired\":true", "\"isRequired\":1", all: true),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static ReadOnlyMemory<byte> FieldsOf(byte[] envelope) => envelope.AsMemory(10, envelope.Length - 11);

    private static byte[] Maximal(string unit, bool escaped, int labelUnits = 160, int optionLabelUnits = 157, int helpTextUnits = 2000)
    {
        string T(int n) => string.Concat(Enumerable.Repeat(unit, n));
        if (escaped)
        {
            var fields = Enumerable.Range(0, 100).Select(i => new Dictionary<string, object>
            {
                ["fieldKey"] = $"k{i:D2}" + new string('a', 77), ["label"] = T(labelUnits), ["helpText"] = T(helpTextUnits), ["isRequired"] = true,
                ["position"] = i, ["type"] = "single_choice",
                ["config"] = new Dictionary<string, object>
                {
                    ["schemaVersion"] = 1,
                    ["options"] = Enumerable.Range(0, 100).Select(o => new Dictionary<string, string> { ["value"] = $"{o:D2}" + T(78), ["label"] = $"{o:D3}" + T(optionLabelUnits) }).ToArray(),
                },
            }).ToArray();
            return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["fields"] = fields }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default });
        }

        var json = new StringBuilder("{\"fields\":[");
        for (var i = 0; i < 100; i++)
        {
            json.Append(i == 0 ? "" : ",").Append("{\"fieldKey\":\"k").Append(i.ToString("D2")).Append('a', 77)
                .Append("\",\"label\":\"").Append(T(labelUnits)).Append("\",\"helpText\":\"").Append(T(helpTextUnits))
                .Append("\",\"isRequired\":true,\"position\":").Append(i).Append(",\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[");
            for (var o = 0; o < 100; o++)
            {
                json.Append(o == 0 ? "" : ",").Append("{\"value\":\"").Append(o.ToString("D2")).Append(T(78)).Append("\",\"label\":\"").Append(o.ToString("D3")).Append(T(optionLabelUnits)).Append("\"}");
            }

            json.Append("]}}");
        }

        return Encoding.UTF8.GetBytes(json.Append("]}").ToString());
    }

    private static byte[] Normal() => Encoding.UTF8.GetBytes("""
        {"fields":[{"fieldKey":"vergi_levhasi","label":"Vergi levhas\u0131","helpText":"PDF, en fazla 10 MB","isRequired":true,"position":0,"type":"file","config":{"schemaVersion":1,"maxFiles":1,"maxBytes":10000000,"allowedMime":["application/pdf"]}},{"fieldKey":"yetkili","label":"Yetkili ad\u0131","isRequired":true,"position":1,"type":"short_text","config":{"schemaVersion":1,"minLength":2,"maxLength":120}},{"fieldKey":"tutar","label":"Tutar","isRequired":true,"position":2,"type":"number","config":{"schemaVersion":1,"min":0,"max":1000000.5,"scale":2}},{"fieldKey":"tarih","label":"Ge\u00e7erlilik","isRequired":false,"position":3,"type":"date","config":{"schemaVersion":1,"min":"2026-01-01"}},{"fieldKey":"tur","label":"\u015eirket t\u00fcr\u00fc","isRequired":true,"position":4,"type":"single_choice","config":{"schemaVersion":1,"options":[{"value":"as","label":"A.\u015e."},{"value":"ltd","label":"Ltd. \u015eti."}]}}]}
        """);

    private static byte[] ManyProblems()
    {
        var options = string.Join(',', Enumerable.Range(0, 100).Select(static i => $"{{\"value\":\"\",\"label\":\"L{i}\"}}"));
        var field = "{\"fieldKey\":\"\",\"label\":\"\",\"isRequired\":1,\"position\":-1,\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[" + options + "]}}";
        return Encoding.UTF8.GetBytes("{\"fields\":[" + string.Join(',', Enumerable.Repeat(field, 100)) + "]}");
    }

    /// <summary>Maximal shape whose labels, option labels and help texts carry W at both edges (trimmed on every member).</summary>
    private static byte[] EdgeW()
    {
        const string W = "\u3000\u0085 ";
        var json = new StringBuilder("{\"fields\":[");
        for (var i = 0; i < 100; i++)
        {
            json.Append(i == 0 ? "" : ",").Append("{\"fieldKey\":\"k").Append(i.ToString("D2")).Append("\",\"label\":\"").Append(W).Append('a', 150).Append(W)
                .Append("\",\"helpText\":\"").Append(W).Append('a', 1990).Append(W).Append("\",\"isRequired\":true,\"position\":").Append(i)
                .Append(",\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[");
            for (var o = 0; o < 100; o++)
            {
                json.Append(o == 0 ? "" : ",").Append("{\"value\":\"v").Append(o.ToString("D2")).Append("\",\"label\":\"").Append(W).Append(o.ToString("D3")).Append('a', 150).Append(W).Append("\"}");
            }

            json.Append("]}}");
        }

        return Encoding.UTF8.GetBytes(json.Append("]}").ToString());
    }

    /// <summary>Help texts of 1000 CR LF pairs (2000 received code points, 1000 canonical).</summary>
    private static byte[] CrLfHelp()
    {
        var help = string.Concat(Enumerable.Repeat("\\r\\n", 1000));
        var field = "{\"fieldKey\":\"k\",\"label\":\"L\",\"helpText\":\"x" + help[..^4] + "y\",\"isRequired\":true,\"position\":0,\"type\":\"date\",\"config\":{\"schemaVersion\":1}}";
        return Encoding.UTF8.GetBytes("{\"fields\":[" + string.Join(',', Enumerable.Repeat(field, 100)) + "]}");
    }

    /// <summary>One field object with 200 000 unknown members, or 200 000 repetitions of a known member.</summary>
    private static byte[] ManyMembers(bool unknown)
    {
        var json = new StringBuilder("{\"fields\":[{\"fieldKey\":\"k\",\"label\":\"L\",\"isRequired\":true,\"position\":0,\"type\":\"date\",\"config\":{\"schemaVersion\":1}");
        for (var i = 0; i < 200_000; i++)
        {
            json.Append(unknown ? $",\"u{i}\":1" : ",\"label\":\"L\"");
        }

        return Encoding.UTF8.GetBytes(json.Append("}]}").ToString());
    }

    private static byte[] Replace(byte[] body, string from, string to, bool all = false)
    {
        var text = Encoding.UTF8.GetString(body);
        if (all)
        {
            return Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal));
        }

        var at = text.LastIndexOf(from, StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text[..at] + to + text[(at + from.Length)..]);
    }

    private static byte[] Truncate(byte[] body)
    {
        // Valid until the last field's last option, then a malformed token: the parser fails late.
        var text = Encoding.UTF8.GetString(body);
        var at = text.LastIndexOf("{\"value\":", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text[..at] + "{\"value\":tru}]}}]}");
    }

    private static byte[] Padded(byte[] body, int size)
    {
        var padded = new byte[size];
        Array.Fill(padded, (byte)' ');
        body.AsSpan(0, body.Length - 1).CopyTo(padded);
        padded[^1] = (byte)'}';
        return padded;
    }
}
