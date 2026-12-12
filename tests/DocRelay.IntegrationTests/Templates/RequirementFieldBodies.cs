using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03 generators of the largest valid request bodies (ADR-020 C-9, T01 evidence §2.3): 100 single_choice fields of
/// 100 options, every text member at its received maximum, unique option values and labels per field. The text unit and
/// the JSON encoding are chosen per case: compact UTF-8, System.Text.Json default escaping (BMP), or escaped supplementary
/// characters (two surrogate escapes per scalar).
/// </summary>
internal static class RequirementFieldBodies
{
    public enum Encoding { CompactUtf8, DefaultEscaped }

    /// <summary>A maximal envelope whose text members are made of <paramref name="unit"/> (one code point).</summary>
    public static byte[] Maximal(string unit, Encoding encoding)
    {
        string T(int n) => string.Concat(Enumerable.Repeat(unit, n));
        var fields = Enumerable.Range(0, 100).Select(i => new Dictionary<string, object>
        {
            ["fieldKey"] = $"k{i:D2}" + new string('a', 77),
            ["label"] = T(160),
            ["helpText"] = T(2000),
            ["isRequired"] = true,
            ["position"] = i % 100,
            ["type"] = "single_choice",
            ["config"] = new Dictionary<string, object>
            {
                ["schemaVersion"] = 1,
                ["options"] = Enumerable.Range(0, 100).Select(o => new Dictionary<string, string>
                {
                    ["value"] = $"{o:D2}" + T(78),
                    ["label"] = $"{o:D3}" + T(157),
                }).ToArray(),
            },
        }).ToArray();
        if (encoding == Encoding.DefaultEscaped)
        {
            // System.Text.Json defaults: every non-ASCII character escaped (\uXXXX; two escapes for a supplementary scalar).
            return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["fields"] = fields }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default });
        }

        // Compact UTF-8 written directly: the built-in encoders escape supplementary characters even when relaxed. The text
        // members contain only the unit, digits and ASCII letters, so nothing needs escaping.
        var json = new StringBuilder("{\"fields\":[");
        for (var i = 0; i < 100; i++)
        {
            json.Append(i == 0 ? "" : ",").Append("{\"fieldKey\":\"k").Append(i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)).Append('a', 77)
                .Append("\",\"label\":\"").Append(T(160)).Append("\",\"helpText\":\"").Append(T(2000))
                .Append("\",\"isRequired\":true,\"position\":").Append(i).Append(",\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[");
            for (var o = 0; o < 100; o++)
            {
                json.Append(o == 0 ? "" : ",").Append("{\"value\":\"").Append(o.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)).Append(T(78))
                    .Append("\",\"label\":\"").Append(o.ToString("D3", System.Globalization.CultureInfo.InvariantCulture)).Append(T(157)).Append("\"}");
            }

            json.Append("]}}");
        }

        return System.Text.Encoding.UTF8.GetBytes(json.Append("]}").ToString());
    }

    /// <summary>The fields array bytes of a maximal envelope (the slice the codec receives).</summary>
    public static ReadOnlyMemory<byte> FieldsOf(byte[] envelope) => envelope.AsMemory(10, envelope.Length - 11);

    /// <summary>A valid envelope padded with whitespace to exactly <paramref name="size"/> bytes.</summary>
    public static byte[] Padded(int size)
    {
        var core = System.Text.Encoding.UTF8.GetBytes("""{"fields":[{"fieldKey":"a","label":"A","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]}""");
        var body = new byte[size];
        Array.Fill(body, (byte)' ');
        core.AsSpan(0, core.Length - 1).CopyTo(body);
        body[^1] = (byte)'}';
        return body;
    }
}

/// <summary>A request body of unknown length (sent chunked) that counts what the server reads and can pause.</summary>
internal sealed class CountingStreamContent : HttpContent
{
    private readonly long total;
    private readonly byte fill;
    private readonly TaskCompletionSource? pauseAfterFirstChunk;
    private long _sent;

    public CountingStreamContent(long total, byte fill, TaskCompletionSource? pauseAfterFirstChunk = null)
    {
        this.total = total;
        this.fill = fill;
        this.pauseAfterFirstChunk = pauseAfterFirstChunk;
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
    }

    public long Sent => Interlocked.Read(ref _sent);

    public TaskCompletionSource FirstChunkSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
    {
        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, fill);
        // A valid JSON prefix, so an early read sees a well-formed start.
        var prefix = "{\"fields\":[\""u8.ToArray();
        await stream.WriteAsync(prefix);
        Interlocked.Add(ref _sent, prefix.Length);
        var first = true;
        while (Interlocked.Read(ref _sent) < total)
        {
            var n = (int)Math.Min(chunk.Length, total - Interlocked.Read(ref _sent));
            await stream.WriteAsync(chunk.AsMemory(0, n));
            await stream.FlushAsync();
            Interlocked.Add(ref _sent, n);
            if (first)
            {
                first = false;
                FirstChunkSent.TrySetResult();
                if (pauseAfterFirstChunk is not null)
                {
                    await pauseAfterFirstChunk.Task;
                }
            }
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false; // no Content-Length: chunked
    }
}
