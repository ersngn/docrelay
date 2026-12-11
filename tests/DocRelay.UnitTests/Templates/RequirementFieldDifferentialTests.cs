using System.Text;
using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.UnitTests.Templates.Reference;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T01-T03 differential tests (architect review A1\u2013A3): the production codec against the frozen reference copy of the
/// merged codec (Reference/, main 9e4f85c) on identical inputs. DT-1: ParseList outcomes (success, truncation, problems in
/// order, canonical strings) over the shared fixtures, the parity corpus and a seeded structural-mutation corpus, for
/// several maxProblems values and path prefixes. DT-2: the stored readers' canonical output against the reference writer
/// applied to the records they return (the readers use the production writer, which an optimization may change).
/// </summary>
public sealed class RequirementFieldDifferentialTests
{
    private static readonly ReferenceCodec Reference = new();
    private static readonly int[] Caps = [1, 10, 100];
    private static readonly string[] Prefixes = ["fields", "", "x.y[3]"];

    private static void AssertSame(string input, string label, bool allCombinations = true)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        foreach (var cap in allCombinations ? Caps : [10])
        {
            foreach (var prefix in allCombinations ? Prefixes : ["fields"])
            {
                var a = Codec.ParseList(bytes, prefix, cap);
                var b = Reference.ParseList(bytes, prefix, cap);
                var where = $"{label} cap={cap} prefix='{prefix}'";
                Assert.True(a.Succeeded == b.Succeeded && a.Truncated == b.Truncated, where);
                Assert.True(a.Problems.SequenceEqual(b.Problems), where);
                Assert.True(a.Fields.Length == b.Fields.Length, where);
                for (var i = 0; i < a.Fields.Length; i++)
                {
                    Assert.True(a.Fields[i].TypeWireValue == b.Fields[i].TypeWireValue && a.Fields[i].ConfigVersion == b.Fields[i].ConfigVersion, where);
                    Assert.True(string.Equals(a.Fields[i].CanonicalConfigJson, b.Fields[i].CanonicalConfigJson, StringComparison.Ordinal), where);
                    Assert.True(string.Equals(a.Fields[i].CanonicalFieldJson, b.Fields[i].CanonicalFieldJson, StringComparison.Ordinal), where);
                }
            }
        }
    }

    private static JsonObject LoadContract(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "contracts", "requirement-fields", file)),
            documentOptions: new System.Text.Json.JsonDocumentOptions { AllowDuplicateProperties = true })!.AsObject();
    }

    [Fact] // DT-1 over the 73 shared fixtures
    public void DT_1_fixtures()
    {
        foreach (var f in LoadContract("fixtures.json")["fixtures"]!.AsArray())
        {
            var input = f!["category"]!.GetValue<string>() == "L" ? f["raw"]!.GetValue<string>() : f["fields"]!.ToJsonString();
            AssertSame(input, f["id"]!.GetValue<string>());
        }
    }

    [Fact] // DT-1 over the parity corpus (3 079 text cases in every member position, 400 number tokens)
    public void DT_1_parity_corpus()
    {
        var parity = LoadContract("parity.json");
        foreach (var c in parity["text"]!.AsArray())
        {
            var escaped = string.Concat(c!["units"]!.AsArray().Select(static u => $"\\u{u!.GetValue<int>():x4}"));
            var member = c["member"]!.GetValue<string>();
            string S(string m, string fallback) => m == member ? escaped : fallback;
            var json = "[{\"fieldKey\":\"" + S("fieldKey", "k") + "\",\"label\":\"" + S("label", "L") + "\"" + (member == "helpText" ? ",\"helpText\":\"" + escaped + "\"" : "") +
                ",\"isRequired\":true,\"position\":0,\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[{\"value\":\"" + S("optionValue", "v") + "\",\"label\":\"" + S("optionLabel", "O") + "\"}]}}]";
            AssertSame(json, c["id"]!.GetValue<string>());
        }

        foreach (var c in parity["numbers"]!.AsArray())
        {
            var token = c!["token"]!.GetValue<string>();
            AssertSame("[{\"fieldKey\":\"n\",\"label\":\"N\",\"isRequired\":true,\"position\":0,\"type\":\"number\",\"config\":{\"schemaVersion\":1,\"min\":" + token + ",\"max\":" + token + ",\"scale\":6}}]", token);
        }
    }

    [Fact] // DT-1 over a seeded structural-mutation corpus (seed logged in the assertion label)
    public void DT_1_seeded_mutations()
    {
        const int Seed = 20261212;
        var random = new Random(Seed);
        var bases = new[]
        {
            """{"fieldKey":"a","label":"A","helpText":"h","isRequired":true,"position":0,"type":"file","config":{"schemaVersion":1,"maxFiles":2,"maxBytes":1000,"allowedMime":["application/pdf","text/csv"]}}""",
            """{"fieldKey":"b","label":"B","isRequired":false,"position":1,"type":"short_text","config":{"schemaVersion":1,"minLength":0,"maxLength":200}}""",
            """{"fieldKey":"c","label":"C","isRequired":true,"position":2,"type":"long_text","config":{"schemaVersion":1,"minLength":5,"maxLength":5000}}""",
            """{"fieldKey":"d","label":"D","isRequired":true,"position":3,"type":"number","config":{"schemaVersion":1,"min":-1.5,"max":10,"scale":2}}""",
            """{"fieldKey":"e","label":"E","isRequired":true,"position":4,"type":"date","config":{"schemaVersion":1,"min":"2024-02-29","max":"2026-12-31"}}""",
            """{"fieldKey":"f","label":"F","isRequired":true,"position":5,"type":"single_choice","config":{"schemaVersion":1,"options":[{"value":"x","label":"X"},{"value":"y","label":"Y"}]}}""",
        };
        string[] texts =
        [
            "\"\"", "\" \"", "\"\\u3000a\\u0085\"", "\"a\\u2028b\"", "\"\\u0958\\u0958\"", "\"a\\r\\nb\\rc\"", "\"\\u0000\"", "\"\\ud800\"", "\"\\udc00x\"",
            "\"\\ud83d\\ude00\"", "\"e\\u0301\"", "\"\\ufeff\"", "\"A\"", "\"\\\"q\\\\\"", "\"" + new string('a', 161) + "\"", "\"a\\u0001\"", "\"\\u0009x\\u000b\"",
            "\" x\"", "\"x \"", "\"\\u00a0\"", "\"k\\u0131l\"",
        ];
        string[] numbers = ["1.0", "1e0", "-0", "1e400", "-1e400", "1e-7", "0.1000000000000000000000000000001", "1234567890123456", "1.50", "100e-2", "2.5e7", "0.5e1", "1.5", "99", "100", "-1", "\"1\"", "null", "true", "[]", "{}"];
        string[] names = ["\"fieldKey\"", "\"Label\"", "\"labelx\"", "\"xlabel\"", "\"\\u006cabel\"", "\"\\ud800\"", "\"options\"", "\"min\"", "\"" + new string('n', 300) + "\""];
        var count = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var fields = Enumerable.Range(0, 1 + random.Next(3)).Select(_ => bases[random.Next(bases.Length)]).ToArray();
            var k = random.Next(fields.Length);
            var f = fields[k];
            switch (random.Next(11))
            {
                case 0: // duplicate a member (valid or invalid second value), first-wins semantics
                    f = f.Replace("\"label\":", random.Next(2) == 0 ? "\"label\":\"\",\"label\":" : "\"label\":\"ok\",\"label\":", StringComparison.Ordinal);
                    break;
                case 1: // unknown member at the field, config or option level
                    var at = random.Next(3) switch { 0 => "{\"fieldKey\"", 1 => "{\"schemaVersion\"", _ => "{\"value\"" };
                    f = f.Replace(at, "{" + names[random.Next(names.Length)] + ":1," + at[1..], StringComparison.Ordinal);
                    break;
                case 2: // a text member replaced
                    var member = new[] { "\"label\":\"[A-F]\"", "\"fieldKey\":\"[a-f]\"", "\"helpText\":\"h\"", "\"label\":\"X\"", "\"value\":\"y\"" }[random.Next(5)];
                    f = System.Text.RegularExpressions.Regex.Replace(f, member, member.Split(':')[0] + ":" + texts[random.Next(texts.Length)]);
                    break;
                case 3: // a number replaced
                    var numeric = new[] { "\"position\":[0-9]", "\"maxFiles\":2", "\"min\":-1.5", "\"scale\":2", "\"maxLength\":200", "\"schemaVersion\":1" }[random.Next(6)];
                    f = System.Text.RegularExpressions.Regex.Replace(f, numeric, numeric.Split(':')[0] + ":" + numbers[random.Next(numbers.Length)]);
                    break;
                case 4: // a member removed
                    var drop = new[] { "\"isRequired\":true,", "\"isRequired\":false,", "\"type\":\"[a-z_]+\",", "\"schemaVersion\":1," }[random.Next(4)];
                    f = System.Text.RegularExpressions.Regex.Replace(f, drop, "");
                    break;
                case 5: // type swapped (another variant's config)
                    f = System.Text.RegularExpressions.Regex.Replace(f, "\"type\":\"[a-z_]+\"", "\"type\":\"" + new[] { "file", "date", "number", "single_choice", "File", "text" }[random.Next(6)] + "\"");
                    break;
                case 6: // duplicate option or MIME (C-8)
                    f = f.Replace("{\"value\":\"y\",\"label\":\"Y\"}", "{\"value\":\"x\",\"label\":\"X \"}", StringComparison.Ordinal).Replace("\"text/csv\"", "\"application/pdf\"", StringComparison.Ordinal);
                    break;
                case 7: // relation problems
                    f = f.Replace("\"minLength\":5", "\"minLength\":5001", StringComparison.Ordinal).Replace("\"min\":-1.5", "\"min\":11", StringComparison.Ordinal).Replace("\"2024-02-29\"", "\"2027-01-01\"", StringComparison.Ordinal);
                    break;
                case 8: // not an object
                    f = new[] { "1", "null", "[]", "\"x\"" }[random.Next(4)];
                    break;
                case 9: // a known member renamed to a case or prefix variant, with no correct spelling present
                    var known = new[] { "\"label\":", "\"fieldKey\":", "\"schemaVersion\":", "\"value\":", "\"isRequired\":" }[random.Next(5)];
                    var variant = random.Next(3) switch
                    {
                        0 => known.ToUpperInvariant(),
                        1 => "\"" + char.ToUpperInvariant(known[1]) + known[2..],
                        _ => known.Insert(known.Length - 2, "s"),
                    };
                    f = f.Replace(known, variant, StringComparison.Ordinal);
                    break;
            }

            fields[k] = f;
            var list = "[" + string.Join(',', fields) + "]";
            if (random.Next(20) == 0)
            {
                list = list[..random.Next(1, list.Length)]; // truncated JSON
            }

            AssertSame(list, $"seed {Seed} case {i}");
            count++;
        }

        Assert.Equal(20_000, count);
    }

    [Fact] // DT-1 on maximal valid bodies
    public void DT_1_maximal_bodies()
    {
        foreach (var unit in new[] { "a", "\U0001F600", "\u3000\u015f" })
        {
            var json = new StringBuilder("[");
            for (var i = 0; i < 100; i++)
            {
                json.Append(i == 0 ? "" : ",").Append("{\"fieldKey\":\"k").Append(i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("\",\"label\":\"").Append(string.Concat(Enumerable.Repeat(unit, 80))).Append("\",\"helpText\":\"").Append(string.Concat(Enumerable.Repeat(unit, 1000)))
                    .Append("\",\"isRequired\":true,\"position\":").Append(i).Append(",\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[");
                for (var o = 0; o < 100; o++)
                {
                    json.Append(o == 0 ? "" : ",").Append("{\"value\":\"v").Append(o).Append("\",\"label\":\"").Append(o).Append(string.Concat(Enumerable.Repeat(unit, 70))).Append("\"}");
                }

                json.Append("]}}");
            }

            var body = json.Append(']').ToString();
            // Valid maximal bodies: cap and prefix only affect outcomes with problems, so one combination suffices.
            AssertSame(body, $"maximal {unit}", allCombinations: false);
            if (unit == "a")
            {
                // One invalid maximal body (a late problem in every field) with every cap and prefix (confirmation review m7).
                AssertSame(body.Replace("\"isRequired\":true", "\"isRequired\":1", StringComparison.Ordinal), "maximal invalid");
            }
        }
    }

    [Fact] // DT-2: stored readers' canonical output versus the reference writer applied to the returned records
    public void DT_2_stored_reader_output_matches_the_reference_writer()
    {
        var labels = Enumerable.Range(1, 0x1F).Concat(Enumerable.Range(0x7F, 0x21)).Select(static c => "a" + (char)c + "b")
            .Concat(["\u2028\u2029", "\"\\", "\U0001F600", "e\u0301", "\uFEFF"]).ToArray();
        var options = string.Join(',', labels.Select((l, i) => "{\"value\":\"v" + i + "\",\"label\":" + System.Text.Json.JsonSerializer.Serialize(l) + "}"));
        var configs = new (string Type, string Json)[]
        {
            ("single_choice", "{\"schemaVersion\":1,\"options\":[" + options + "]}"),
            ("number", "{\"schemaVersion\":1,\"min\":1234567890.123456,\"max\":1.500,\"scale\":6}"),
            ("number", "{\"schemaVersion\":1,\"min\":-0.000001,\"max\":0,\"scale\":6}"),
            ("number", "{\"schemaVersion\":1,\"min\":1e2,\"max\":100.000,\"scale\":0}"),
            ("date", "{\"schemaVersion\":1,\"min\":\"0001-01-01\",\"max\":\"9999-12-31\"}"),
            ("file", "{\"schemaVersion\":1,\"maxFiles\":10,\"maxBytes\":25000000,\"allowedMime\":[\"text/csv\",\"application/pdf\"]}"),
            ("short_text", "{\"schemaVersion\":1,\"minLength\":0,\"maxLength\":200}"),
            ("long_text", "{\"schemaVersion\":1,\"minLength\":5,\"maxLength\":5000}"),
        };
        foreach (var (type, json) in configs)
        {
            var read = Codec.ReadStoredConfig(type, 1, json);
            Assert.Equal(StoredConfigFault.None, read.Fault);
            Assert.Equal(ReferenceCanonicalJson.Config(read.Config!), read.CanonicalConfigJson);

            var row = new StoredRequirementFieldColumns("k", "L\u0001\r", "h\u001f\n", true, 7, type, 1, json);
            var field = Codec.ReadStoredField(row);
            Assert.Equal(StoredConfigFault.None, field.Fault);
            Assert.Equal(ReferenceCanonicalJson.Field(field.Field!, ReferenceCanonicalJson.Config(field.Field!.Config)), field.CanonicalFieldJson);
        }

        var snapshot = "[" + string.Join(',', configs.Select((c, i) => "{\"fieldKey\":\"k" + i + "\",\"label\":\"L\\u0002\",\"isRequired\":true,\"position\":" + i + ",\"type\":\"" + c.Type + "\",\"config\":" + c.Json + "}")) + "]";
        var list = Codec.ReadStoredFieldList(snapshot, 1);
        Assert.Equal(StoredConfigFault.None, list.Fault);
        foreach (var f in list.Fields)
        {
            Assert.Equal(ReferenceCanonicalJson.Field(f.Field!, ReferenceCanonicalJson.Config(f.Field!.Config)), f.CanonicalFieldJson);
        }
    }
}

/// <summary>
/// T01-T03 (confirmation review m5): the frozen reference copy must never call production Templates code, otherwise DT-1
/// and DT-2 would silently compare production with itself.
/// </summary>
public sealed class ReferenceCopyIndependenceTests
{
    [Fact]
    public void The_reference_copy_references_nothing_in_the_Templates_Domain_or_Infrastructure_assemblies()
    {
        var forbidden = new[] { typeof(DocRelay.Templates.Domain.RequirementFields.RequirementFieldRules).Assembly, typeof(DocRelay.Templates.Infrastructure.RequirementFields.RequirementFieldCodec).Assembly };
        var types = typeof(ReferenceCodec).Assembly.GetTypes().Where(static t => t.Namespace?.StartsWith("DocRelay.UnitTests.Templates.Reference", StringComparison.Ordinal) == true).ToList();
        Assert.Contains(typeof(ReferenceCodec), types);
        const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        var opcodes = typeof(System.Reflection.Emit.OpCodes).GetFields().Select(static f => (System.Reflection.Emit.OpCode)f.GetValue(null)!).ToDictionary(static o => o.Value);
        foreach (var method in types.SelectMany(t => t.GetMethods(All).Cast<System.Reflection.MethodBase>().Concat(t.GetConstructors(All))))
        {
            var il = method.GetMethodBody()?.GetILAsByteArray();
            for (var i = 0; il is not null && i < il.Length;)
            {
                var op = il[i] == 0xFE ? opcodes[unchecked((short)(0xFE00 | il[i + 1]))] : opcodes[il[i]];
                i += il[i] == 0xFE ? 2 : 1;
                switch (op.OperandType)
                {
                    case System.Reflection.Emit.OperandType.InlineMethod or System.Reflection.Emit.OperandType.InlineField or System.Reflection.Emit.OperandType.InlineType or System.Reflection.Emit.OperandType.InlineTok:
                        var genericType = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : null;
                        var genericMethod = method.IsGenericMethod ? method.GetGenericArguments() : null;
                        var member = method.Module.ResolveMember(BitConverter.ToInt32(il, i), genericType, genericMethod);
                        var assembly = member is Type t ? t.Assembly : member?.DeclaringType?.Assembly;
                        Assert.False(forbidden.Contains(assembly), $"{method.DeclaringType!.Name}.{method.Name} references {member} in {assembly?.GetName().Name}");
                        i += 4;
                        break;
                    case System.Reflection.Emit.OperandType.InlineSwitch:
                        i += 4 + (4 * BitConverter.ToInt32(il, i));
                        break;
                    case System.Reflection.Emit.OperandType.InlineNone:
                        break;
                    case System.Reflection.Emit.OperandType.ShortInlineBrTarget or System.Reflection.Emit.OperandType.ShortInlineI or System.Reflection.Emit.OperandType.ShortInlineVar:
                        i += 1;
                        break;
                    case System.Reflection.Emit.OperandType.InlineVar:
                        i += 2;
                        break;
                    case System.Reflection.Emit.OperandType.InlineI8 or System.Reflection.Emit.OperandType.InlineR:
                        i += 8;
                        break;
                    default:
                        i += 4;
                        break;
                }
            }
        }
    }
}
