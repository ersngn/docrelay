using System.Formats.Cbor;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>One request the SDK tried to send. Nothing ever leaves the process.</summary>
public sealed record FakeAwsRequest(HttpMethod Method, Uri Uri, string? Target, string? ContentType, byte[] Body, IReadOnlyDictionary<string, string> Headers)
{
    public string BodyText => Encoding.UTF8.GetString(Body);

    /// <summary>The operation name for query (STS, IAM), JSON (KMS), CBOR (tagging) and REST protocols.</summary>
    public string Operation =>
        Target is { } t ? t[(t.LastIndexOf('.') + 1)..]
        : Uri.AbsolutePath.Contains("/operation/", StringComparison.Ordinal) ? Uri.AbsolutePath[(Uri.AbsolutePath.LastIndexOf('/') + 1)..]
        : HttpUtility.ParseQueryString(BodyText)["Action"] ?? $"{Method} {Uri.AbsolutePath}";

    public string? Form(string name) => HttpUtility.ParseQueryString(BodyText)[name];
}

/// <summary>An in-memory transport for the AWS SDK clients (<see cref="AwsTransport.ForTests"/>).</summary>
public sealed class FakeAwsHandler(Func<FakeAwsRequest, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<FakeAwsRequest> Requests { get; } = [];

    /// <summary>When set, the handler waits on it (honouring cancellation) before answering.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var recorded = new FakeAwsRequest(request.Method, request.RequestUri!, headers.GetValueOrDefault("x-amz-target"),
            request.Content?.Headers.ContentType?.MediaType, body, headers);
        lock (Requests)
        {
            Requests.Add(recorded);
        }

        Entered.TrySetResult();
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return respond(recorded);
    }

    public static HttpResponseMessage Xml(string xml, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK, string contentType = "application/x-amz-json-1.1") =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, contentType) };

    public static HttpResponseMessage Cbor(byte[] cbor, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(cbor) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/cbor");
        response.Headers.Add("smithy-protocol", "rpc-v2-cbor");
        return response;
    }

    public static HttpResponseMessage QueryError(string code, HttpStatusCode status = HttpStatusCode.Forbidden) =>
        Xml($"<ErrorResponse><Error><Type>Sender</Type><Code>{code}</Code><Message>synthetic message naming arn:aws:iam::000000000000:role/drtest/secret-detail</Message></Error><RequestId>r</RequestId></ErrorResponse>", status);

    public static HttpResponseMessage JsonError(string type, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        Json($"{{\"__type\":\"{type}\",\"message\":\"synthetic message naming arn:aws:kms:eu-central-1:000000000000:key/secret-detail\"}}", status);
}

/// <summary>
/// A synthetic control plane built from <see cref="Synthetic.Manifest"/>: STS, IAM, KMS, tagging, Access
/// Analyzer and S3 Control answer in their real wire formats (query/XML, JSON 1.1, REST-JSON, RPC v2 CBOR,
/// REST-XML). Switches inject one deviation at a time. Every page size is 1 so pagination is always exercised.
/// </summary>
public sealed class SyntheticControlPlane
{
    private const string StsNs = "https://sts.amazonaws.com/doc/2011-06-15/";
    private const string IamNs = "https://iam.amazonaws.com/doc/2010-05-08/";

    public SyntheticControlPlane(ResourceManifest? manifest = null)
    {
        Manifest = manifest ?? Synthetic.Manifest();
        Handler = new FakeAwsHandler(Respond);
        Transport = AwsTransport.ForTests(Handler);
    }

    public ResourceManifest Manifest { get; }

    public FakeAwsHandler Handler { get; }

    public AwsTransport Transport { get; }

    public string CallerArn { get; set; } = $"arn:aws:sts::{Synthetic.Account}:assumed-role/AWSReservedSSO_DrSandboxTestRunner_0a1b2c3d/operator";

    public string? AssumedArnOverride { get; set; }

    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The synthetic "now" used for session expiry (tests with a fake clock set it to that clock).</summary>
    public DateTimeOffset? Now { get; set; }

    public bool RotationDisabled { get; set; }

    public bool WrongKeyPolicy { get; set; }

    public bool KeyTagMissing { get; set; }

    public bool ExtraRole { get; set; }

    public bool StopAttached { get; set; }

    public bool BoundaryMissing { get; set; }

    public bool ExtraTaggedResource { get; set; }

    public bool MissingTaggedKey { get; set; }

    public string AnalyzerStatus { get; set; } = "ACTIVE";

    public bool StaleAnalysis { get; set; }

    public bool ActiveFinding { get; set; }

    public bool AccountBpaPartial { get; set; }

    public bool AccountBpaAbsent { get; set; }

    /// <summary>Operation name → error response (one-off failure injection).</summary>
    public Dictionary<string, Func<HttpResponseMessage>> Failures { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<FakeAwsRequest> Requests => Handler.Requests;

    private static string Doc => Synthetic.ConfigDocument;

    private HttpResponseMessage Respond(FakeAwsRequest r)
    {
        if (Failures.TryGetValue(r.Operation, out var failure))
        {
            return failure();
        }

        return r.Uri.Host switch
        {
            "sts.eu-central-1.amazonaws.com" => Sts(r),
            "iam.amazonaws.com" => Iam(r),
            "kms.eu-central-1.amazonaws.com" => Kms(r),
            "tagging.eu-central-1.amazonaws.com" => Tagging(r),
            "access-analyzer.eu-central-1.amazonaws.com" => AccessAnalyzer(r),
            var h when h == $"{Synthetic.Account}.s3-control.eu-central-1.amazonaws.com" => S3Control(r),
            _ => new HttpResponseMessage(HttpStatusCode.MisdirectedRequest),
        };
    }

    private HttpResponseMessage Sts(FakeAwsRequest r)
    {
        if (r.Operation == "GetCallerIdentity")
        {
            return FakeAwsHandler.Xml($"<GetCallerIdentityResponse xmlns=\"{StsNs}\"><GetCallerIdentityResult><Arn>{CallerArn}</Arn><UserId>SYNTHETICID:operator</UserId><Account>{Synthetic.Account}</Account></GetCallerIdentityResult><ResponseMetadata><RequestId>r</RequestId></ResponseMetadata></GetCallerIdentityResponse>");
        }

        var roleArn = r.Form("RoleArn")!;
        var session = r.Form("RoleSessionName")!;
        var roleName = roleArn[(roleArn.LastIndexOf('/') + 1)..];
        var arn = AssumedArnOverride ?? $"arn:aws:sts::{Synthetic.Account}:assumed-role/{roleName}/{session}";
        var expires = ((Now ?? DateTimeOffset.UtcNow).UtcDateTime + SessionLifetime).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        return FakeAwsHandler.Xml($"<AssumeRoleResponse xmlns=\"{StsNs}\"><AssumeRoleResult><Credentials><AccessKeyId>SYNTHETICSESSIONKEY</AccessKeyId><SecretAccessKey>synthetic-secret</SecretAccessKey><SessionToken>synthetic-token</SessionToken><Expiration>{expires}</Expiration></Credentials><AssumedRoleUser><Arn>{arn}</Arn><AssumedRoleId>SYNTHETICID:{session}</AssumedRoleId></AssumedRoleUser></AssumeRoleResult><ResponseMetadata><RequestId>r</RequestId></ResponseMetadata></AssumeRoleResponse>");
    }

    private List<string> RoleArns() =>
        [.. Manifest.Roles.Select(x => x.Arn), .. ExtraRole ? new[] { $"arn:aws:iam::{Synthetic.Account}:role/drtest/drtest-unexpected" } : []];

    private HttpResponseMessage Iam(FakeAwsRequest r)
    {
        string Wrap(string op, string inner) => $"<{op}Response xmlns=\"{IamNs}\"><{op}Result>{inner}</{op}Result><ResponseMetadata><RequestId>r</RequestId></ResponseMetadata></{op}Response>";
        var encoded = Uri.EscapeDataString(Doc);
        switch (r.Operation)
        {
            case "ListRoles":
            {
                var arns = RoleArns();
                var index = int.Parse(r.Form("Marker") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
                var arn = arns[index];
                var name = arn[(arn.LastIndexOf('/') + 1)..];
                var more = index + 1 < arns.Count;
                return FakeAwsHandler.Xml(Wrap("ListRoles", $"<IsTruncated>{(more ? "true" : "false")}</IsTruncated>{(more ? $"<Marker>{index + 1}</Marker>" : "")}<Roles><member><Path>/drtest/</Path><RoleName>{name}</RoleName><RoleId>SYNTHETICID</RoleId><Arn>{arn}</Arn><CreateDate>2027-01-15T08:00:00Z</CreateDate></member></Roles>"));
            }

            case "GetRole":
            {
                var name = r.Form("RoleName")!;
                var arn = $"arn:aws:iam::{Synthetic.Account}:role/drtest/{name}";
                var boundary = BoundaryMissing ? "" : $"<PermissionsBoundary><PermissionsBoundaryType>Policy</PermissionsBoundaryType><PermissionsBoundaryArn>arn:aws:iam::{Synthetic.Account}:policy/{HarnessConstants.BoundaryPolicyName}</PermissionsBoundaryArn></PermissionsBoundary>";
                return FakeAwsHandler.Xml(Wrap("GetRole", $"<Role><Path>/drtest/</Path><RoleName>{name}</RoleName><RoleId>SYNTHETICID</RoleId><Arn>{arn}</Arn><CreateDate>2027-01-15T08:00:00Z</CreateDate><AssumeRolePolicyDocument>{encoded}</AssumeRolePolicyDocument><MaxSessionDuration>3600</MaxSessionDuration>{boundary}</Role>"));
            }

            case "ListRolePolicies":
                return FakeAwsHandler.Xml(Wrap("ListRolePolicies", "<IsTruncated>false</IsTruncated><PolicyNames></PolicyNames>"));
            case "ListAttachedRolePolicies":
            {
                var first = r.Form("Marker") is null;
                var name = first ? "drtest-run-policy" : "drtest-stop";
                var attached = first || StopAttached
                    ? $"<member><PolicyName>{name}</PolicyName><PolicyArn>arn:aws:iam::{Synthetic.Account}:policy/{name}</PolicyArn></member>"
                    : "";
                var more = first && StopAttached;
                return FakeAwsHandler.Xml(Wrap("ListAttachedRolePolicies", $"<IsTruncated>{(more ? "true" : "false")}</IsTruncated>{(more ? "<Marker>1</Marker>" : "")}<AttachedPolicies>{attached}</AttachedPolicies>"));
            }

            case "GetPolicy":
                return FakeAwsHandler.Xml(Wrap("GetPolicy", $"<Policy><PolicyName>p</PolicyName><Arn>{r.Form("PolicyArn")}</Arn><DefaultVersionId>v3</DefaultVersionId></Policy>"));
            case "GetPolicyVersion":
                return FakeAwsHandler.Xml(Wrap("GetPolicyVersion", $"<PolicyVersion><Document>{encoded}</Document><VersionId>{r.Form("VersionId")}</VersionId><IsDefaultVersion>true</IsDefaultVersion></PolicyVersion>"));
            default:
                return FakeAwsHandler.QueryError("InvalidAction", HttpStatusCode.BadRequest);
        }
    }

    private HttpResponseMessage Kms(FakeAwsRequest r)
    {
        using var doc = JsonDocument.Parse(r.BodyText);
        var keyId = doc.RootElement.GetProperty("KeyId").GetString()!;
        switch (r.Operation)
        {
            case "DescribeKey":
                return FakeAwsHandler.Json(JsonSerializer.Serialize(new
                {
                    KeyMetadata = new
                    {
                        Arn = keyId, AWSAccountId = Synthetic.Account, KeyId = keyId[(keyId.LastIndexOf('/') + 1)..], KeyState = "Enabled",
                        KeyManager = "CUSTOMER", KeySpec = "SYMMETRIC_DEFAULT", KeyUsage = "ENCRYPT_DECRYPT", Origin = "AWS_KMS", MultiRegion = false, Enabled = true,
                    },
                }));
            case "GetKeyRotationStatus":
                return FakeAwsHandler.Json(JsonSerializer.Serialize(new { KeyRotationEnabled = !RotationDisabled }));
            case "ListResourceTags":
            {
                var first = !doc.RootElement.TryGetProperty("Marker", out _);
                var tags = Synthetic.Tags().ToList();
                var tag = first ? tags[0] : tags[1];
                var value = KeyTagMissing && !first ? "other" : tag.Value;
                return FakeAwsHandler.Json(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["Tags"] = new[] { new { TagKey = tag.Key, TagValue = value } },
                    ["Truncated"] = first,
                    ["NextMarker"] = first ? "page-2" : null,
                }));
            }

            case "GetKeyPolicy":
                return FakeAwsHandler.Json(JsonSerializer.Serialize(new { Policy = WrongKeyPolicy ? "{\"changed\":true}" : Doc, PolicyName = "default" }));
            default:
                return FakeAwsHandler.JsonError("UnknownOperationException");
        }
    }

    private HttpResponseMessage Tagging(FakeAwsRequest r)
    {
        var token = ReadCborString(r.Body, "PaginationToken");
        var arns = Manifest.Buckets.Select(b => $"arn:aws:s3:::{b.Name}").Concat(Manifest.Keys.Select(k => k.Arn)).ToList();
        if (MissingTaggedKey)
        {
            arns.RemoveAt(arns.Count - 1);
        }

        if (ExtraTaggedResource)
        {
            arns.Add($"arn:aws:s3:::drtest-{Manifest.RunId}-unexpected");
        }

        var index = string.IsNullOrEmpty(token) ? 0 : int.Parse(token, System.Globalization.CultureInfo.InvariantCulture);
        var writer = new CborWriter();
        writer.WriteStartMap(null);
        writer.WriteTextString("ResourceTagMappingList");
        writer.WriteStartArray(1);
        writer.WriteStartMap(null);
        writer.WriteTextString("ResourceARN");
        writer.WriteTextString(arns[index]);
        writer.WriteEndMap();
        writer.WriteEndArray();
        writer.WriteTextString("PaginationToken");
        writer.WriteTextString(index + 1 < arns.Count ? (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
        writer.WriteEndMap();
        return FakeAwsHandler.Cbor(writer.Encode());
    }

    private static string? ReadCborString(byte[] body, string field)
    {
        if (body.Length == 0)
        {
            return null;
        }

        var reader = new CborReader(body);
        reader.ReadStartMap();
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            var name = reader.ReadTextString();
            if (name == field && reader.PeekState() == CborReaderState.TextString)
            {
                return reader.ReadTextString();
            }

            reader.SkipValue();
        }

        return null;
    }

    private HttpResponseMessage AccessAnalyzer(FakeAwsRequest r)
    {
        var analyzerArn = $"arn:aws:access-analyzer:eu-central-1:{Synthetic.Account}:analyzer/{AccessAnalyzerInspector.AnalyzerName}";
        if (r.Method == HttpMethod.Get && r.Uri.AbsolutePath.StartsWith("/analyzer/", StringComparison.Ordinal))
        {
            return FakeAwsHandler.Json(JsonSerializer.Serialize(new { analyzer = new { arn = analyzerArn, name = AccessAnalyzerInspector.AnalyzerName, type = "ACCOUNT", status = AnalyzerStatus, createdAt = "2027-01-15T07:00:00Z" } }), contentType: "application/json");
        }

        if (r.Method == HttpMethod.Get && r.Uri.AbsolutePath == "/analyzed-resource")
        {
            var resource = HttpUtility.ParseQueryString(r.Uri.Query)["resourceArn"];
            var analyzedAt = StaleAnalysis ? Manifest.LastSetupChange.AddMinutes(-5) : Manifest.LastSetupChange.AddMinutes(10);
            return FakeAwsHandler.Json(JsonSerializer.Serialize(new
            {
                resource = new
                {
                    resourceArn = resource, resourceType = "AWS::S3::Bucket", createdAt = "2027-01-15T07:00:00Z",
                    analyzedAt = analyzedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                    updatedAt = "2027-01-15T07:00:00Z", isPublic = false, resourceOwnerAccount = Synthetic.Account,
                },
            }), contentType: "application/json");
        }

        if (r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/finding")
        {
            using var body = JsonDocument.Parse(r.BodyText);
            var first = !body.RootElement.TryGetProperty("nextToken", out _);
            var finding = new
            {
                id = first ? "f-1" : "f-2", resource = first ? "arn:aws:s3:::someone-elses-bucket" : (ActiveFinding ? $"arn:aws:s3:::{Manifest.Buckets[0].Name}" : "arn:aws:s3:::another-bucket"),
                resourceType = "AWS::S3::Bucket", resourceOwnerAccount = Synthetic.Account, status = "ACTIVE", condition = new { }, createdAt = "2027-01-15T07:00:00Z",
                analyzedAt = "2027-01-15T07:00:00Z", updatedAt = "2027-01-15T07:00:00Z",
            };
            return FakeAwsHandler.Json(JsonSerializer.Serialize(new Dictionary<string, object?> { ["findings"] = new[] { finding }, ["nextToken"] = first ? "next" : null }), contentType: "application/json");
        }

        return FakeAwsHandler.Json("{\"message\":\"not modelled\"}", HttpStatusCode.NotFound, "application/json");
    }

    private HttpResponseMessage S3Control(FakeAwsRequest r)
    {
        if (AccountBpaAbsent)
        {
            return FakeAwsHandler.Xml("<Error><Code>NoSuchPublicAccessBlockConfiguration</Code><Message>none</Message></Error>", HttpStatusCode.NotFound);
        }

        var policy = AccountBpaPartial ? "false" : "true";
        return FakeAwsHandler.Xml($"<PublicAccessBlockConfiguration xmlns=\"http://awss3control.amazonaws.com/doc/2018-08-20/\"><BlockPublicAcls>true</BlockPublicAcls><IgnorePublicAcls>true</IgnorePublicAcls><BlockPublicPolicy>{policy}</BlockPublicPolicy><RestrictPublicBuckets>true</RestrictPublicBuckets></PublicAccessBlockConfiguration>");
    }
}
