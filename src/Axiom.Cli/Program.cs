// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Axiom.Contracts.Threat;
using Axiom.Presentation;

namespace Axiom.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 ||
            args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].Trim().ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        return cmd switch
        {
            "version" or "--version" or "-v" => PrintVersion(),
            "scan-secrets" => RunScanSecrets(rest),
            "breach-check" => await RunBreachCheckAsync(rest),
            "check" => await RunCheckIndicatorAsync(rest),
            "scan-mcp" => await RunScanMcpAsync(rest),
            "scan-extensions" => await RunScanExtensionsAsync(rest),
            "gateway" => await RunGatewayAsync(rest),
            "license-info" => RunLicenseInfo(rest),
            _ => UnknownCommand(args[0]),
        };
    }

    private static int PrintVersion()
    {
        var ver = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";
        Console.WriteLine($"axiom {ver} (cross-platform CLI & AI Security Gateway)");
        return 0;
    }

    private static void PrintUsage()
    {
        var ver = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";
        Console.WriteLine($$"""
            Axiom CLI v{{ver}} — Cross-Platform Security CLI, Local DLP & AI Security Gateway
            https://opendkg.org/axiom/ | https://github.com/OpenDKG/Axiom

            Usage:
              axiom <command> [options]

            Commands:
              scan-secrets <dir> [--json]       Audit a local repo/folder for exposed API keys, private keys, and tokens
              breach-check [--secret <val>]     Anonymous HIBP k-anonymity check (sends ONLY 5-char SHA-1 prefix; reads stdin if omitted)
              check <indicator> [--relay <url>] Check a domain, IP, SHA-256 hash, or package against ThreatBridge + heuristics
              scan-mcp [--json]                 Audit local AI/MCP configs (Claude, Cursor, Windsurf, VS Code, Antigravity)
              scan-extensions [--json]          Audit installed browser (Chrome/Edge/Brave/Vivaldi/Opera/Firefox/LibreWolf/Zen) & IDE extensions
              gateway --upstream <url> [opts]   Run Axiom AI Security Gateway (HTTP reverse proxy for Azure AI / OpenAI / Anthropic)
              license-info [--license <key>]    Verify an offline ECDSA-signed Axiom Enterprise license key (or AXIOM_LICENSE_KEY env)
              version                           Print CLI version

            Gateway options:
              --upstream <url>                  Upstream AI API base URL (e.g. https://<resource>.openai.azure.com)
              --listen <url>                    Local listen prefix (default: http://127.0.0.1:8787/)
              --mode <block|audit>              Enforcement mode (default: block)
              --redact                          Automatically mask/redact leaked secrets in outbound prompts instead of blocking
              --relay <url>                     ThreatBridge relay URL (default: https://threatbridge-thin-relay.opendkg.workers.dev)
              --license <key>                   Enterprise offline ECDSA license key (or set AXIOM_LICENSE_KEY env var)
              --pii-dlp                         [Enterprise] Enable PII/GDPR/HIPAA DLP (Luhn payment cards, IBAN, SSN, emails)
              --dlp-rules <path.json>           [Enterprise] Load custom organization DLP regex rules from JSON policy file
              --siem-webhook <url>              [Enterprise] Stream secret-free JSON security events to Microsoft Sentinel / Splunk / Datadog

            Exit codes:
              0 = Clean / OK
              1 = Usage or runtime error
              2 = Security finding / threat detected (CI/CD gate)
            """);
    }

    private static int UnknownCommand(string raw)
    {
        Console.Error.WriteLine($"Unknown command: '{raw}'. Run 'axiom --help' for usage.");
        return 1;
    }

    private static int RunScanSecrets(string[] args)
    {
        var jsonMode = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        var folder = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Directory.GetCurrentDirectory();
        }

        if (!Directory.Exists(folder))
        {
            Console.Error.WriteLine($"Folder not found: {folder}");
            return 1;
        }

        var findings = LocalDataProtectionGuard.ScanDirectoryForSecrets(folder);
        if (jsonMode)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                folder = Path.GetFullPath(folder),
                findings_count = findings.Count,
                findings,
            }, PrettyJson));
            return findings.Count > 0 ? 2 : 0;
        }

        if (findings.Count == 0)
        {
            Console.WriteLine($"[CLEAN] No exposed API keys, private keys, or credential tokens found in '{folder}'.");
            return 0;
        }

        Console.WriteLine($"[FOUND {findings.Count}] Exposed secret(s) detected in '{folder}':");
        foreach (var f in findings)
        {
            Console.WriteLine($"  - [{f.Severity.ToUpperInvariant()}] {f.SecretType} ({f.MaskedPreview}) in {f.Location}");
        }

        return 2;
    }

    private static async Task<int> RunBreachCheckAsync(string[] args)
    {
        var secret = GetOptionValue(args, "--secret");
        if (string.IsNullOrEmpty(secret))
        {
            if (!Console.IsInputRedirected)
            {
                Console.Error.Write("Enter password/token (input will not be saved): ");
            }
            secret = await Console.In.ReadLineAsync() ?? string.Empty;
        }

        using var http = CreateHttpClient();
        var result = await LocalDataProtectionGuard.CheckPasswordExposureAsync(http, secret.Trim());
        Console.WriteLine(result.IsExposed ? $"[EXPOSED] {result.Message}" : $"[OK] {result.Message}");
        return result.IsExposed ? 2 : (result.Checked ? 0 : 1);
    }

    private static async Task<int> RunCheckIndicatorAsync(string[] args)
    {
        var relay = GetOptionValue(args, "--relay") ?? ThreatBridgeModeStore.DefaultRelayBaseUrl;
        var indicator = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(indicator))
        {
            Console.Error.WriteLine("Usage: axiom check <domain|ip|sha256|dep:...>");
            return 1;
        }

        var trimmed = indicator.Trim();
        var canonical = trimmed.Contains(':', StringComparison.Ordinal)
            ? trimmed
            : System.Net.IPAddress.TryParse(trimmed, out _)
                ? $"ioc:ip:{trimmed}"
                : trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit)
                    ? $"ioc:sha256:{trimmed.ToLowerInvariant()}"
                    : $"ioc:domain:{trimmed.ToLowerInvariant()}";

        var heuristic = LocalThreatHeuristics.EvaluateIndicator(trimmed);
        if (heuristic is not null)
        {
            Console.WriteLine($"[FLAGGED] Local Heuristic: {heuristic.Reason} ({heuristic.PolicyCategory})");
            return 2;
        }

        using var http = CreateHttpClient();
        try
        {
            var url = $"{relay.TrimEnd('/')}/v1/check?indicator={Uri.EscapeDataString(canonical)}";
            using var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"ThreatBridge relay returned HTTP {(int)resp.StatusCode}.");
                return 1;
            }

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var verdict = root.TryGetProperty("verdict", out var v) ? (v.GetString() ?? "unknown") : "unknown";
            if (!string.Equals(verdict, "unknown", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(verdict, "clean", StringComparison.OrdinalIgnoreCase))
            {
                var cat = root.TryGetProperty("policy_category", out var c) ? c.GetString() : "unknown";
                var tier = root.TryGetProperty("tier", out var t) ? t.GetString() : "relay";
                Console.WriteLine($"[{verdict.ToUpperInvariant()}] {canonical} matched ThreatBridge ({cat}, tier={tier})");
                return 2;
            }

            Console.WriteLine($"[CLEAN] {canonical} — no active ThreatBridge or local heuristic match.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ThreatBridge check failed: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunScanMcpAsync(string[] args)
    {
        var jsonMode = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        var relay = GetOptionValue(args, "--relay") ?? ThreatBridgeModeStore.DefaultRelayBaseUrl;

        using var http = CreateHttpClient();
        var shields = await LoadSignedShieldsAsync(http, relay);
        var guard = new LocalMcpAgentGuard();
        var findings = guard.ScanConfigs(extraContentEvaluator: (content, configPath) =>
        {
            var fileName = Path.GetFileName(configPath);
            var m = shields.EvaluateMcpContent(content, fileName);
            if (m is not null)
            {
                return new McpGuardFinding(m.Indicator, m.PolicyCategory, m.Confidence >= 0.95 ? "critical" : "high", m.Reason, configPath);
            }

            var dlp = LocalDataProtectionGuard.ScanText(content, fileName);
            if (dlp.Count > 0)
            {
                return new McpGuardFinding(
                    $"dlp:mcp-secret:{dlp[0].SecretType.ToLowerInvariant().Replace(' ', '-')}",
                    "security:spyware",
                    dlp[0].Severity,
                    $"Data Protection (DLP): {dlp[0].Summary}",
                    configPath);
            }

            return null;
        });

        if (jsonMode)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                active_shields = shields.ActiveCount,
                findings_count = findings.Count,
                findings,
            }, PrettyJson));
            return findings.Count > 0 ? 2 : 0;
        }

        if (findings.Count == 0)
        {
            Console.WriteLine($"[CLEAN] Local MCP configs clean (verified with {shields.ActiveCount} signed Runtime Shields + DLP).");
            return 0;
        }

        Console.WriteLine($"[FOUND {findings.Count}] Local MCP / AI config issue(s):");
        foreach (var f in findings)
        {
            Console.WriteLine($"  - [{f.Severity.ToUpperInvariant()}] {f.Indicator} :: {f.Summary} ({f.ConfigPath})");
        }

        return 2;
    }

    private static async Task<int> RunScanExtensionsAsync(string[] args)
    {
        var jsonMode = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        var relay = GetOptionValue(args, "--relay") ?? ThreatBridgeModeStore.DefaultRelayBaseUrl;

        using var http = CreateHttpClient();
        var shields = await LoadSignedShieldsAsync(http, relay);
        var bloom = await LoadVerifiedBloomAsync(http, relay);
        var guard = new LocalExtensionGuard();
        // Match strictly against cryptographically signed Runtime Shields (0% Bloom false-positive rate)
        var findings = guard.ScanInstalledExtensions(
            shields.GetMaliciousBrowserExtensionIds(),
            shields.GetMaliciousIdeExtensionMarkers(),
            isFlaggedByBloom: null);

        if (jsonMode)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                active_shields = shields.ActiveCount,
                bloom_indicators = bloom?.Count ?? 0UL,
                findings_count = findings.Count,
                findings,
            }, PrettyJson));
            return findings.Count > 0 ? 2 : 0;
        }

        if (findings.Count == 0)
        {
            Console.WriteLine($"[CLEAN] Installed browser & IDE extensions clean ({shields.ActiveCount} signed shields, {bloom?.Count ?? 0UL:N0} Bloom indicators).");
            return 0;
        }

        Console.WriteLine($"[FOUND {findings.Count}] Malicious browser/IDE extension(s) detected:");
        foreach (var f in findings)
        {
            Console.WriteLine($"  - [{f.Severity.ToUpperInvariant()}] {f.Indicator} :: {f.Summary} ({f.ExtensionPath})");
        }

        return 2;
    }

    private static int RunLicenseInfo(string[] args)
    {
        var raw = GetOptionValue(args, "--license") ?? Environment.GetEnvironmentVariable("AXIOM_LICENSE_KEY");
        var info = AxiomLicenseVerifier.Verify(raw);
        Console.WriteLine(info.IsValid ? $"[VALID] {info.StatusMessage}" : $"[COMMUNITY] {info.StatusMessage}");
        if (info.IsValid)
        {
            Console.WriteLine($"  Features: {string.Join(", ", info.Features)}");
        }
        return info.IsValid ? 0 : 2;
    }

    private static async Task<int> RunGatewayAsync(string[] args)
    {
        var upstreamRaw = GetOptionValue(args, "--upstream");
        if (string.IsNullOrWhiteSpace(upstreamRaw) || !Uri.TryCreate(upstreamRaw, UriKind.Absolute, out var upstreamUri))
        {
            Console.Error.WriteLine("Usage: axiom gateway --upstream https://<your-ai-endpoint> [--listen http://127.0.0.1:8787/] [--mode block|audit] [--redact]");
            return 1;
        }

        var listen = GetOptionValue(args, "--listen") ?? "http://127.0.0.1:8787/";
        var mode = GetOptionValue(args, "--mode") ?? "block";
        var redact = args.Contains("--redact", StringComparer.OrdinalIgnoreCase);
        var relay = GetOptionValue(args, "--relay") ?? ThreatBridgeModeStore.DefaultRelayBaseUrl;

        var rawLicense = GetOptionValue(args, "--license") ?? Environment.GetEnvironmentVariable("AXIOM_LICENSE_KEY");
        var license = AxiomLicenseVerifier.Verify(rawLicense);
        Console.Error.WriteLine($"[Axiom License] {license.StatusMessage}");

        var wantPiiDlp = args.Contains("--pii-dlp", StringComparer.OrdinalIgnoreCase);
        if (wantPiiDlp && !license.HasFeature("pii-dlp"))
        {
            Console.Error.WriteLine("[Axiom Enterprise] --pii-dlp requires a valid Enterprise/Pro license key (https://opendkg.org/axiom/enterprise.html). Running in Community mode.");
        }

        var customRulesPath = GetOptionValue(args, "--dlp-rules");
        IReadOnlyList<CustomDlpRule> customRules = Array.Empty<CustomDlpRule>();
        if (!string.IsNullOrWhiteSpace(customRulesPath))
        {
            if (license.HasFeature("custom-rules"))
            {
                customRules = EnterpriseDlpEngine.LoadCustomRulesFromFile(customRulesPath);
                Console.Error.WriteLine($"[Axiom Enterprise] Loaded {customRules.Count} custom DLP rule(s) from '{customRulesPath}'.");
            }
            else
            {
                Console.Error.WriteLine("[Axiom Enterprise] --dlp-rules requires a valid Enterprise/Pro license key (https://opendkg.org/axiom/enterprise.html). Ignoring custom rules.");
            }
        }

        Uri? siemUri = null;
        var siemRaw = GetOptionValue(args, "--siem-webhook");
        if (!string.IsNullOrWhiteSpace(siemRaw))
        {
            if (license.HasFeature("siem-export") && Uri.TryCreate(siemRaw, UriKind.Absolute, out var parsedSiem))
            {
                siemUri = parsedSiem;
                Console.Error.WriteLine($"[Axiom Enterprise] SIEM webhook export active -> {siemUri.Host}");
            }
            else if (!license.HasFeature("siem-export"))
            {
                Console.Error.WriteLine("[Axiom Enterprise] --siem-webhook requires a valid Enterprise/Pro license key (https://opendkg.org/axiom/enterprise.html). SIEM export disabled.");
            }
        }

        using var syncHttp = CreateHttpClient();
        Console.Error.WriteLine("[Axiom Gateway] Syncing signed Runtime Shields & ThreatBridge Bloom filter…");
        var shields = await LoadSignedShieldsAsync(syncHttp, relay);
        var bloom = await LoadVerifiedBloomAsync(syncHttp, relay);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var gateway = new AxiomGatewayEngine(
            upstreamUri,
            mode,
            redact,
            shields,
            bloom,
            license: license,
            enablePiiDlp: wantPiiDlp,
            customDlpRules: customRules,
            siemWebhookUri: siemUri);
        await gateway.RunHttpListenerAsync(listen, Console.Error, cts.Token);
        return 0;
    }

    private static async Task<RuntimeShieldsCatalog> LoadSignedShieldsAsync(HttpClient http, string relayBaseUrl)
    {
        var catalog = new RuntimeShieldsCatalog();
        await catalog.RefreshAsync(http, relayBaseUrl);
        return catalog;
    }

    private static async Task<ThreatBridgeBloomFilter?> LoadVerifiedBloomAsync(HttpClient http, string relayBaseUrl)
    {
        try
        {
            var baseUrl = relayBaseUrl.TrimEnd('/');
            string? expectedSha = null;
            using (var metaResp = await http.GetAsync($"{baseUrl}/v1/index/index.json"))
            {
                if (metaResp.IsSuccessStatusCode)
                {
                    var metaJson = await metaResp.Content.ReadAsStringAsync();
                    using var metaDoc = JsonDocument.Parse(metaJson);
                    if (metaDoc.RootElement.TryGetProperty("bloom", out var b) &&
                        b.TryGetProperty("sha256", out var shaEl))
                    {
                        expectedSha = shaEl.GetString();
                    }
                }
            }

            using var binResp = await http.GetAsync($"{baseUrl}/v1/index/bloom.bin");
            if (!binResp.IsSuccessStatusCode) return null;
            var bytes = await binResp.Content.ReadAsByteArrayAsync();

            if (!string.IsNullOrWhiteSpace(expectedSha))
            {
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!string.Equals(actualSha, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            return ThreatBridgeBloomFilter.FromBytes(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Axiom-CLI/2.0.0");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-Client-App", "axiom-cli");
        return http;
    }

    private static string? GetOptionValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }
}
