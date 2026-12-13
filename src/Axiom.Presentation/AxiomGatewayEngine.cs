// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Axiom.Contracts.Threat;

namespace Axiom.Presentation;

public sealed record GatewayInspectionResult(
    bool Blocked,
    string Action,
    string ProcessedBody,
    int SecretsRedacted,
    IReadOnlyList<string> Findings);

public sealed record GatewayStatsSnapshot(
    long RequestsInspected,
    long RequestsBlocked,
    long RequestsAudited,
    long SecretsRedacted,
    int ActiveRuntimeShields,
    ulong BloomIndicatorCount);

/// <summary>
/// Headless AI Security Gateway engine that sits as an HTTP reverse proxy between an
/// application server and cloud AI endpoints (e.g. Microsoft Azure OpenAI / Foundry,
/// OpenAI, Anthropic, or custom LLM APIs).
/// Inspects outbound prompts for leaked secrets (DLP) and prompt-injection/tool-poisoning
/// payloads, and inspects AI responses against ThreatBridge Bloom + signed Runtime Shields.
/// </summary>
public sealed class AxiomGatewayEngine : IDisposable
{
    private const int MaxInspectedBodyBytes = 4 * 1024 * 1024; // 4 MiB safety cap to keep gateway RAM bounded
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex UrlHostRegex = new(
        @"https?://([a-zA-Z0-9.-]+\.[a-zA-Z]{2,})(?::\d+)?(?:/[^\s""'<>)]*)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly (string Name, Regex Pattern)[] RedactablePatterns =
    [
        ("PEM-PRIVATE-KEY", new Regex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA |ENCRYPTED )?PRIVATE KEY-----[\s\S]{0,8192}?-----END (?:RSA |EC |OPENSSH |DSA |ENCRYPTED )?PRIVATE KEY-----", RegexOptions.Compiled, RegexTimeout)),
        ("PGP-PRIVATE-KEY", new Regex(@"-----BEGIN PGP PRIVATE KEY BLOCK-----[\s\S]{0,16384}?-----END PGP PRIVATE KEY BLOCK-----", RegexOptions.Compiled, RegexTimeout)),
        ("PUTTY-PRIVATE-KEY", new Regex(@"PuTTY-User-Key-File-\d+:[^\r\n]*", RegexOptions.Compiled, RegexTimeout)),
        ("AI-API-KEY", new Regex(@"\bsk-(?:proj-|ant-api\d{2}-)?[A-Za-z0-9_-]{24,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("STRIPE-SECRET", new Regex(@"\b(?:sk|rk)_live_[A-Za-z0-9]{20,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("GITHUB-TOKEN", new Regex(@"\b(?:ghp_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})\b", RegexOptions.Compiled, RegexTimeout)),
        ("GITLAB-TOKEN", new Regex(@"\bglpat-[A-Za-z0-9_-]{20,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("AWS-ACCESS-KEY", new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled, RegexTimeout)),
        ("AWS-SECRET-KEY", new Regex(@"(?i)\baws_secret_access_key\s*[:=]\s*['""]?[A-Za-z0-9/+=]{40}['""]?", RegexOptions.Compiled, RegexTimeout)),
        ("SLACK-TOKEN", new Regex(@"\bxox[baprs]-[0-9A-Za-z-]{12,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("GOOGLE-API-KEY", new Regex(@"\bAIza[0-9A-Za-z_-]{35}\b", RegexOptions.Compiled, RegexTimeout)),
        ("OPENDKG-TOKEN", new Regex(@"\bopd_[A-Za-z0-9_-]{16,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("TELEGRAM-BOT-TOKEN", new Regex(@"\b\d{8,11}:AA[A-Za-z0-9_-]{33}\b", RegexOptions.Compiled, RegexTimeout)),
        ("JWT-TOKEN", new Regex(@"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("DB-CONNECTION-STRING", new Regex(@"(?i)\b(?:postgres|postgresql|mysql|mongodb(?:\+srv)?|redis|amqp|mssql)://[^:\s/'""]+:[^@\s'""]{4,}@[^\s'""]+", RegexOptions.Compiled, RegexTimeout)),
        ("BEARER-TOKEN", new Regex(@"(?i)\bAuthorization\s*:\s*Bearer\s+[A-Za-z0-9._-]{20,}", RegexOptions.Compiled, RegexTimeout)),
        ("HARDCODED-SECRET", new Regex(@"(?i)\b(?:DB_PASSWORD|DATABASE_PASSWORD|API_SECRET|CLIENT_SECRET|JWT_SECRET|APP_SECRET)\s*[:=]\s*['""]?[^\s'""#]{8,}['""]?", RegexOptions.Compiled, RegexTimeout)),
    ];

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailers", "Transfer-Encoding", "Upgrade", "Host", "Content-Length",
        "Accept-Encoding", "Content-Encoding",
    };

    private readonly Uri _upstreamBaseUri;
    private readonly string _mode;
    private readonly bool _redactSecrets;
    private readonly RuntimeShieldsCatalog _runtimeShields;
    private readonly ThreatBridgeBloomFilter? _bloom;
    private readonly AxiomLicenseInfo _license;
    private readonly bool _enablePiiDlp;
    private readonly IReadOnlyList<CustomDlpRule> _customDlpRules;
    private readonly Uri? _siemWebhookUri;
    private readonly HttpClient _upstreamHttp;
    private readonly bool _ownsHttp;
    private long _requestsInspected;
    private long _requestsBlocked;
    private long _requestsAudited;
    private long _secretsRedacted;
    private bool _disposed;

    public AxiomGatewayEngine(
        Uri upstreamBaseUri,
        string mode = "block",
        bool redactSecrets = false,
        RuntimeShieldsCatalog? runtimeShields = null,
        ThreatBridgeBloomFilter? bloom = null,
        HttpClient? upstreamHttp = null,
        AxiomLicenseInfo? license = null,
        bool enablePiiDlp = false,
        IReadOnlyList<CustomDlpRule>? customDlpRules = null,
        Uri? siemWebhookUri = null)
    {
        _upstreamBaseUri = upstreamBaseUri ?? throw new ArgumentNullException(nameof(upstreamBaseUri));
        _mode = string.Equals(mode, "audit", StringComparison.OrdinalIgnoreCase) ? "audit" : "block";
        _redactSecrets = redactSecrets;
        _runtimeShields = runtimeShields ?? new RuntimeShieldsCatalog();
        _bloom = bloom;
        _license = license ?? AxiomLicenseInfo.Community();
        _enablePiiDlp = enablePiiDlp && _license.HasFeature("pii-dlp");
        _customDlpRules = _license.HasFeature("custom-rules") && customDlpRules is not null
            ? customDlpRules
            : Array.Empty<CustomDlpRule>();
        _siemWebhookUri = _license.HasFeature("siem-export") ? siemWebhookUri : null;
        _ownsHttp = upstreamHttp is null;
        _upstreamHttp = upstreamHttp ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        })
        {
            Timeout = TimeSpan.FromMinutes(5),
        };
    }

    public string Mode => _mode;

    public bool RedactSecrets => _redactSecrets;

    public Uri UpstreamBaseUri => _upstreamBaseUri;

    public AxiomLicenseInfo License => _license;

    public bool IsPiiDlpActive => _enablePiiDlp;

    public int ActiveCustomRuleCount => _customDlpRules.Count;

    public bool IsSiemExportActive => _siemWebhookUri is not null;

    public static Uri BuildUpstreamUri(Uri upstreamBaseUri, string rawPathAndQuery)
    {
        var basePath = upstreamBaseUri.AbsolutePath.TrimEnd('/');
        var incoming = string.IsNullOrEmpty(rawPathAndQuery) ? "/" : rawPathAndQuery;
        if (!incoming.StartsWith('/'))
        {
            incoming = "/" + incoming;
        }

        // Preserve any base path prefix (e.g. Azure OpenAI /openai/deployments/<name>)
        var combined = string.IsNullOrEmpty(basePath) || incoming.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase)
            ? incoming
            : basePath + incoming;

        var authority = upstreamBaseUri.GetLeftPart(UriPartial.Authority);
        return new Uri(authority + combined, UriKind.Absolute);
    }

    public GatewayStatsSnapshot GetStats() => new(
        Interlocked.Read(ref _requestsInspected),
        Interlocked.Read(ref _requestsBlocked),
        Interlocked.Read(ref _requestsAudited),
        Interlocked.Read(ref _secretsRedacted),
        _runtimeShields.ActiveCount,
        _bloom?.Count ?? 0UL);

    private static readonly Regex JsonUnicodeEscapeRegex = new(
        @"\\u([0-9a-fA-F]{4})",
        RegexOptions.Compiled,
        RegexTimeout);

    private static string DecodeJsonUnicodeEscapes(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains(@"\u", StringComparison.Ordinal))
        {
            return input;
        }

        return JsonUnicodeEscapeRegex.Replace(input, m =>
        {
            var code = Convert.ToInt32(m.Groups[1].Value, 16);
            return ((char)code).ToString();
        });
    }

    public GatewayInspectionResult InspectOutboundPayload(string body, string pathLabel = "/ai")
    {
        var findings = new List<string>();
        var processed = body ?? string.Empty;
        var redactedCount = 0;

        if (string.IsNullOrEmpty(processed))
        {
            return new GatewayInspectionResult(false, "allowed", processed, 0, findings);
        }

        // 1. Local DLP & Secret Guard (inspect both raw text and JSON \uXXXX-decoded form to defeat escape bypasses)
        var decodedForScan = DecodeJsonUnicodeEscapes(processed);
        var dlpHits = LocalDataProtectionGuard.ScanText(decodedForScan, $"gateway:{pathLabel}");
        if (dlpHits.Count > 0)
        {
            foreach (var hit in dlpHits)
            {
                findings.Add($"DLP: {hit.SecretType} ({hit.MaskedPreview})");
            }

            if (_redactSecrets)
            {
                var target = ReferenceEquals(decodedForScan, processed) ? processed : decodedForScan;
                foreach (var (name, regex) in RedactablePatterns)
                {
                    target = regex.Replace(target, _ =>
                    {
                        redactedCount++;
                        return $"[AXIOM-REDACTED:{name}]";
                    });
                }

                processed = target;
            }
        }

        // 1b. Enterprise PII / GDPR / HIPAA DLP & Custom Organization Rules (requires valid signed license)
        if (_enablePiiDlp || _customDlpRules.Count > 0)
        {
            var ent = EnterpriseDlpEngine.Inspect(processed, _enablePiiDlp, _customDlpRules, _redactSecrets);
            if (ent.Findings.Count > 0)
            {
                findings.AddRange(ent.Findings);
                processed = ent.ProcessedText;
                redactedCount += ent.RedactedCount;
            }
        }

        // 2. Cryptographically signed Runtime Shields (prompt injection, hidden Unicode, tool poisoning)
        var shieldHit = _runtimeShields.EvaluateMcpContent(processed, pathLabel);
        if (shieldHit is not null)
        {
            findings.Add($"Shield: {shieldHit.Reason}");
        }

        if (findings.Count == 0)
        {
            return new GatewayInspectionResult(false, "allowed", processed, 0, findings);
        }

        // If secrets were redacted and no Runtime Shield fired, allow the sanitized request through
        if (redactedCount > 0 && shieldHit is null)
        {
            return new GatewayInspectionResult(false, "redacted", processed, redactedCount, findings);
        }

        if (string.Equals(_mode, "block", StringComparison.OrdinalIgnoreCase))
        {
            return new GatewayInspectionResult(true, "blocked", processed, redactedCount, findings);
        }

        return new GatewayInspectionResult(false, "audited", processed, redactedCount, findings);
    }

    public GatewayInspectionResult InspectInboundResponse(string body, string pathLabel = "/ai")
    {
        var findings = new List<string>();
        var processed = body ?? string.Empty;
        var redactedCount = 0;
        if (string.IsNullOrWhiteSpace(processed))
        {
            return new GatewayInspectionResult(false, "allowed", processed, 0, findings);
        }

        // 0. Local DLP & Secret Guard on AI response (prevent secret leaks returning from upstream)
        var dlpHits = LocalDataProtectionGuard.ScanText(DecodeJsonUnicodeEscapes(processed), $"response:{pathLabel}");
        if (dlpHits.Count > 0)
        {
            foreach (var hit in dlpHits)
            {
                findings.Add($"Response DLP: {hit.SecretType} ({hit.MaskedPreview})");
            }

            if (_redactSecrets)
            {
                foreach (var (name, regex) in RedactablePatterns)
                {
                    processed = regex.Replace(processed, _ =>
                    {
                        redactedCount++;
                        return $"[AXIOM-REDACTED:{name}]";
                    });
                }
            }
        }

        // 1. Runtime Shields on AI response / tool calls
        var shieldHit = _runtimeShields.EvaluateMcpContent(processed, $"response:{pathLabel}");
        if (shieldHit is not null)
        {
            findings.Add($"Response Shield: {shieldHit.Reason}");
        }

        // 2. Check URLs returned by the AI model against ThreatBridge Bloom + local phishing heuristics
        var checkedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in UrlHostRegex.Matches(processed))
        {
            if (checkedHosts.Count >= 25) break;
            var host = match.Groups[1].Value.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(host) || !checkedHosts.Add(host)) continue;

            var indicator = $"ioc:domain:{host}";
            if (!LocalThreatHeuristics.IsProtectedInfrastructureIndicator(indicator) &&
                _bloom is not null &&
                _bloom.MightContain(indicator))
            {
                findings.Add($"ThreatBridge Bloom Match: {host}");
                continue;
            }

            var heuristic = LocalThreatHeuristics.EvaluateIndicator(host);
            if (heuristic is not null)
            {
                findings.Add($"Heuristic ({host}): {heuristic.Reason}");
            }
        }

        if (findings.Count == 0)
        {
            return new GatewayInspectionResult(false, "allowed", processed, 0, findings);
        }

        if (redactedCount > 0 && shieldHit is null && findings.Count == dlpHits.Count)
        {
            return new GatewayInspectionResult(false, "redacted", processed, redactedCount, findings);
        }

        var blocked = string.Equals(_mode, "block", StringComparison.OrdinalIgnoreCase);
        return new GatewayInspectionResult(blocked, blocked ? "blocked" : "audited", processed, redactedCount, findings);
    }

    public async Task RunHttpListenerAsync(string listenPrefix, TextWriter logOutput, CancellationToken ct)
    {
        if (!listenPrefix.EndsWith('/'))
        {
            listenPrefix += "/";
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add(listenPrefix);
        listener.Start();

        await logOutput.WriteLineAsync(
            $"[Axiom Gateway] Listening on {listenPrefix} -> {_upstreamBaseUri} (mode={_mode}, redact={_redactSecrets}, tier={_license.Tier}, pii_dlp={_enablePiiDlp}, custom_rules={_customDlpRules.Count}, siem={_siemWebhookUri is not null}, shields={_runtimeShields.ActiveCount}, bloom={_bloom?.Count ?? 0UL})")
            .ConfigureAwait(false);

        using var reg = ct.Register(() =>
        {
            try { listener.Stop(); } catch { }
        });

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(ctx, logOutput, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, TextWriter logOutput, CancellationToken ct)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            var rawPath = req.RawUrl ?? "/";
            if (string.Equals(rawPath, "/_axiom/health", StringComparison.OrdinalIgnoreCase))
            {
                var stats = GetStats();
                var healthJson = JsonSerializer.Serialize(new
                {
                    status = "ok",
                    service = "axiom-ai-gateway",
                    version = typeof(AxiomGatewayEngine).Assembly.GetName().Version?.ToString(3) ?? "2.1.0",
                    mode = _mode,
                    redact = _redactSecrets,
                    upstream = _upstreamBaseUri.ToString(),
                    license = new
                    {
                        valid = _license.IsValid,
                        org = _license.Organization,
                        tier = _license.Tier,
                        pii_dlp = _enablePiiDlp,
                        custom_rules = _customDlpRules.Count,
                        siem_export = _siemWebhookUri is not null,
                    },
                    stats,
                });
                await WriteJsonResponseAsync(resp, 200, healthJson, "allowed", 0, ct).ConfigureAwait(false);
                return;
            }

            Interlocked.Increment(ref _requestsInspected);

            // 0. Inspect URL path & query string for leaked secrets (e.g. ?api_key=sk_live_...)
            var unescapedUrl = Uri.UnescapeDataString(rawPath);
            var urlCheck = InspectOutboundPayload(unescapedUrl, "url");
            if (urlCheck.SecretsRedacted > 0)
            {
                Interlocked.Add(ref _secretsRedacted, urlCheck.SecretsRedacted);
                rawPath = urlCheck.ProcessedBody;
            }
            if (urlCheck.Blocked)
            {
                Interlocked.Increment(ref _requestsBlocked);
                await logOutput.WriteLineAsync($"[BLOCKED OUTBOUND URL] {req.HttpMethod} :: {string.Join(" | ", urlCheck.Findings)}").ConfigureAwait(false);
                var errJson = JsonSerializer.Serialize(new
                {
                    error = new
                    {
                        code = "axiom_gateway_blocked",
                        message = "Request URL/query blocked by Axiom AI Security Gateway (DLP policy).",
                        findings = urlCheck.Findings,
                    },
                });
                await WriteJsonResponseAsync(resp, 403, errJson, "blocked", urlCheck.Findings.Count, ct).ConfigureAwait(false);
                return;
            }

            string? reqBody = null;
            var contentType = req.ContentType ?? string.Empty;
            var reqContentEncoding = (req.Headers["Content-Encoding"] ?? string.Empty).Trim().ToLowerInvariant();
            var isGzipRequest = reqContentEncoding == "gzip";
            var isTextLike = IsTextLikeContentType(contentType) || req.ContentLength64 == 0;
            if (req.HasEntityBody && isTextLike)
            {
                if (req.ContentLength64 > MaxInspectedBodyBytes)
                {
                    var errJson = JsonSerializer.Serialize(new
                    {
                        error = new
                        {
                            code = "axiom_gateway_payload_too_large",
                            message = $"Request body exceeds Axiom Gateway inspection cap ({MaxInspectedBodyBytes / (1024 * 1024)} MiB).",
                        },
                    });
                    await WriteJsonResponseAsync(resp, 413, errJson, "blocked", 1, ct).ConfigureAwait(false);
                    return;
                }

                Stream bodyStream = req.InputStream;
                System.IO.Compression.GZipStream? gzipStream = null;
                if (isGzipRequest)
                {
                    gzipStream = new System.IO.Compression.GZipStream(req.InputStream, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
                    bodyStream = gzipStream;
                }

                (bool readOk, string boundedBody) readResult;
                try
                {
                    readResult = await TryReadBoundedTextAsync(bodyStream, req.ContentEncoding ?? Encoding.UTF8, MaxInspectedBodyBytes, ct).ConfigureAwait(false);
                }
                finally
                {
                    if (gzipStream is not null)
                    {
                        await gzipStream.DisposeAsync().ConfigureAwait(false);
                    }
                }

                var (readOk, boundedBody) = readResult;
                if (!readOk)
                {
                    var errJson = JsonSerializer.Serialize(new
                    {
                        error = new
                        {
                            code = "axiom_gateway_payload_too_large",
                            message = $"Request body exceeds Axiom Gateway inspection cap ({MaxInspectedBodyBytes / (1024 * 1024)} MiB).",
                        },
                    });
                    await WriteJsonResponseAsync(resp, 413, errJson, "blocked", 1, ct).ConfigureAwait(false);
                    return;
                }

                reqBody = boundedBody;

                var outbound = InspectOutboundPayload(reqBody, rawPath);
                if (outbound.SecretsRedacted > 0)
                {
                    Interlocked.Add(ref _secretsRedacted, outbound.SecretsRedacted);
                }

                if (outbound.Blocked)
                {
                    Interlocked.Increment(ref _requestsBlocked);
                    await logOutput.WriteLineAsync($"[BLOCKED OUTBOUND] {req.HttpMethod} {rawPath} :: {string.Join(" | ", outbound.Findings)}").ConfigureAwait(false);
                    if (_siemWebhookUri is not null)
                    {
                        _ = EnterpriseDlpEngine.TryEmitSiemEventAsync(_upstreamHttp, _siemWebhookUri, _license, "outbound", "blocked", rawPath, outbound.SecretsRedacted, outbound.Findings);
                    }
                    var errJson = JsonSerializer.Serialize(new
                    {
                        error = new
                        {
                            code = "axiom_gateway_blocked",
                            message = "Request blocked by Axiom AI Security Gateway (DLP / Runtime Shield policy).",
                            findings = outbound.Findings,
                        },
                    });
                    await WriteJsonResponseAsync(resp, 403, errJson, "blocked", outbound.Findings.Count, ct).ConfigureAwait(false);
                    return;
                }

                if (outbound.Findings.Count > 0)
                {
                    Interlocked.Increment(ref _requestsAudited);
                    await logOutput.WriteLineAsync($"[{outbound.Action.ToUpperInvariant()} OUTBOUND] {req.HttpMethod} {rawPath} :: {string.Join(" | ", outbound.Findings)}").ConfigureAwait(false);
                    if (_siemWebhookUri is not null)
                    {
                        _ = EnterpriseDlpEngine.TryEmitSiemEventAsync(_upstreamHttp, _siemWebhookUri, _license, "outbound", outbound.Action, rawPath, outbound.SecretsRedacted, outbound.Findings);
                    }
                }

                reqBody = outbound.ProcessedBody;
            }

            var targetUri = BuildUpstreamUri(_upstreamBaseUri, rawPath);
            using var upstreamReq = new HttpRequestMessage(new HttpMethod(req.HttpMethod), targetUri);

            foreach (string? headerName in req.Headers.AllKeys)
            {
                if (string.IsNullOrWhiteSpace(headerName) ||
                    HopByHopHeaders.Contains(headerName) ||
                    (isGzipRequest && string.Equals(headerName, "Content-Encoding", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var val = req.Headers[headerName];
                if (val is null) continue;
                upstreamReq.Headers.TryAddWithoutValidation(headerName, val);
            }

            if (reqBody is not null)
            {
                var mediaType = string.IsNullOrWhiteSpace(contentType)
                    ? "application/json"
                    : contentType.Split(';')[0].Trim();
                upstreamReq.Content = new StringContent(reqBody, Encoding.UTF8, mediaType);
            }
            else if (req.HasEntityBody)
            {
                upstreamReq.Content = new StreamContent(req.InputStream);
                if (!string.IsNullOrWhiteSpace(contentType))
                {
                    upstreamReq.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                }
            }

            using var upstreamResp = await _upstreamHttp.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var upstreamCt = upstreamResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var isStreaming = upstreamCt.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

            var respLen = upstreamResp.Content.Headers.ContentLength;
            if (!isStreaming && IsTextLikeContentType(upstreamCt) && (!respLen.HasValue || respLen.Value <= MaxInspectedBodyBytes))
            {
                var respText = await upstreamResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var inbound = InspectInboundResponse(respText, rawPath);
                if (inbound.Blocked)
                {
                    Interlocked.Increment(ref _requestsBlocked);
                    await logOutput.WriteLineAsync($"[BLOCKED INBOUND] {req.HttpMethod} {rawPath} :: {string.Join(" | ", inbound.Findings)}").ConfigureAwait(false);
                    var errJson = JsonSerializer.Serialize(new
                    {
                        error = new
                        {
                            code = "axiom_gateway_response_blocked",
                            message = "AI response blocked by Axiom AI Security Gateway (malicious URL or injection detected).",
                            findings = inbound.Findings,
                        },
                    });
                    await WriteJsonResponseAsync(resp, 502, errJson, "blocked", inbound.Findings.Count, ct).ConfigureAwait(false);
                    return;
                }

                if (inbound.Findings.Count > 0)
                {
                    Interlocked.Increment(ref _requestsAudited);
                    await logOutput.WriteLineAsync($"[AUDITED INBOUND] {req.HttpMethod} {rawPath} :: {string.Join(" | ", inbound.Findings)}").ConfigureAwait(false);
                }

                resp.StatusCode = (int)upstreamResp.StatusCode;
                CopyResponseHeaders(upstreamResp, resp);
                resp.Headers["X-Axiom-Gateway"] = "2.0.0";
                resp.Headers["X-Axiom-Action"] = inbound.Action;
                resp.Headers["X-Axiom-Findings"] = inbound.Findings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);

                var bytes = Encoding.UTF8.GetBytes(inbound.ProcessedBody);
                resp.ContentLength64 = bytes.Length;
                await resp.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                resp.Close();
                return;
            }

            // Streaming (SSE) or binary pass-through after outbound inspection succeeded
            resp.StatusCode = (int)upstreamResp.StatusCode;
            CopyResponseHeaders(upstreamResp, resp);
            resp.Headers["X-Axiom-Gateway"] = "2.0.0";
            resp.Headers["X-Axiom-Action"] = "streamed";
            await using var stream = await upstreamResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await stream.CopyToAsync(resp.OutputStream, ct).ConfigureAwait(false);
            resp.Close();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await logOutput.WriteLineAsync($"[GATEWAY ERROR] {ex.Message}").ConfigureAwait(false);
            try
            {
                var errJson = JsonSerializer.Serialize(new
                {
                    error = new
                    {
                        code = "axiom_gateway_upstream_error",
                        message = "Upstream AI endpoint error.",
                    },
                });
                await WriteJsonResponseAsync(resp, 502, errJson, "error", 0, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Client disconnected
            }
        }
    }

    private static async Task<(bool WithinLimit, string Text)> TryReadBoundedTextAsync(
        Stream stream,
        Encoding encoding,
        int maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
            {
                return (false, string.Empty);
            }
            ms.Write(buffer, 0, read);
        }

        return (true, encoding.GetString(ms.GetBuffer(), 0, (int)ms.Length));
    }

    private static bool IsTextLikeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return true;
        return contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("text/", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyResponseHeaders(HttpResponseMessage upstreamResp, HttpListenerResponse resp)
    {
        foreach (var h in upstreamResp.Headers)
        {
            if (HopByHopHeaders.Contains(h.Key)) continue;
            try { resp.Headers[h.Key] = string.Join(", ", h.Value); } catch { }
        }

        foreach (var h in upstreamResp.Content.Headers)
        {
            if (HopByHopHeaders.Contains(h.Key)) continue;
            if (string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                resp.ContentType = string.Join(", ", h.Value);
                continue;
            }
            try { resp.Headers[h.Key] = string.Join(", ", h.Value); } catch { }
        }
    }

    private static async Task WriteJsonResponseAsync(
        HttpListenerResponse resp,
        int statusCode,
        string json,
        string action,
        int findingsCount,
        CancellationToken ct)
    {
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.Headers["X-Axiom-Gateway"] = "2.0.0";
        resp.Headers["X-Axiom-Action"] = action;
        resp.Headers["X-Axiom-Findings"] = findingsCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var bytes = Encoding.UTF8.GetBytes(json);
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        resp.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp)
        {
            _upstreamHttp.Dispose();
        }
    }
}
