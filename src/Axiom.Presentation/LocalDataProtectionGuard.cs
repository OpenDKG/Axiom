// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Axiom.Presentation;

public sealed record DataProtectionFinding(
    string SecretType,
    string Severity,
    string MaskedPreview,
    string Location,
    string Summary);

public sealed record BreachExposureResult(
    bool Checked,
    bool IsExposed,
    int BreachCount,
    string Message);

/// <summary>
/// Local-first Data Protection (DLP &amp; Secret Guard) for Axiom.
/// 1. Detects exposed API keys, private keys, tokens, and sensitive credential exfiltration locally.
///    Never stores or displays raw secrets (strict masked previews only).
/// 2. Scans local project/workspace folders for exposed secrets or unignored .env files before upload/AI sharing.
/// 3. Performs privacy-preserving k-anonymity password breach checks against HIBP (sends ONLY the first 5 SHA-1 hex chars).
/// </summary>
public static class LocalDataProtectionGuard
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly (string Name, string Severity, Regex Pattern)[] SecretPatterns =
    [
        ("PEM Private Key", "critical", new Regex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA |PGP )?PRIVATE KEY-----", RegexOptions.Compiled, RegexTimeout)),
        ("OpenAI / Anthropic API Key", "critical", new Regex(@"\bsk-(?:proj-|ant-api\d{2}-)?[A-Za-z0-9_-]{24,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("Stripe Live Secret Key", "critical", new Regex(@"\b(?:sk|rk)_live_[A-Za-z0-9]{20,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("GitHub Personal Access Token", "critical", new Regex(@"\b(?:ghp_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})\b", RegexOptions.Compiled, RegexTimeout)),
        ("AWS Access Key ID", "high", new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled, RegexTimeout)),
        ("Slack Token", "high", new Regex(@"\bxox[baprs]-[0-9A-Za-z-]{12,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("Google API Key", "high", new Regex(@"\bAIza[0-9A-Za-z_-]{35}\b", RegexOptions.Compiled, RegexTimeout)),
        ("OpenDKG Access Token", "high", new Regex(@"\bopd_[A-Za-z0-9_-]{16,}\b", RegexOptions.Compiled, RegexTimeout)),
        ("Telegram Bot Token", "high", new Regex(@"\b\d{8,11}:AA[A-Za-z0-9_-]{33}\b", RegexOptions.Compiled, RegexTimeout)),
    ];

    private static readonly string[] ExfilCommandNeedles =
    [
        "curl ", "wget ", "invoke-webrequest", "invoke-restmethod", "nc ", "ncat ",
    ];

    private static readonly string[] ExfilUploadIndicators =
    [
        " -d ", " --data", " -f ", " --form", " -t ", " --upload-file",
        "-body", "-infile", " -method post", " -x post", " -x put",
        "post-file", "upload", "| nc ", "| ncat ", "| curl ",
    ];

    private static readonly string[] SensitiveTargetNeedles =
    [
        "id_rsa", "id_ed25519", ".aws/credentials", @".aws\credentials",
        "login data", "exodus.wallet", "metamask", ".env",
    ];

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "target", "dist", "build", ".venv", "venv", ".vs", ".idea", "packages",
    };

    private static readonly HashSet<string> ScannableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", ".json", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".txt", ".md",
        ".js", ".ts", ".tsx", ".jsx", ".py", ".cs", ".go", ".rs", ".java", ".sh", ".ps1", ".bat", ".xml", ".properties",
    };

    public static string MaskSecret(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length <= 8)
        {
            return "[REDACTED]";
        }

        if (raw.StartsWith("-----BEGIN", StringComparison.Ordinal))
        {
            return "-----BEGIN … PRIVATE KEY-----";
        }

        return $"{raw[..4]}…{raw[^2..]}";
    }

    public static IReadOnlyList<DataProtectionFinding> ScanText(string? content, string sourceLabel)
    {
        var findings = new List<DataProtectionFinding>();
        if (string.IsNullOrWhiteSpace(content))
        {
            return findings;
        }

        foreach (var (name, severity, regex) in SecretPatterns)
        {
            var match = regex.Match(content);
            if (!match.Success) continue;
            var masked = MaskSecret(match.Value);
            findings.Add(new DataProtectionFinding(
                name,
                severity,
                masked,
                sourceLabel,
                $"Exposed {name} ({masked}) detected in {sourceLabel}."));
        }

        return findings;
    }

    public static LocalHeuristicMatch? EvaluateCommandLineForDataLeak(string? commandLine, string processName)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var lower = commandLine.ToLowerInvariant();

        // Ignore legitimate SSH/SCP key authentication (-i ~/.ssh/id_ed25519)
        if ((lower.Contains("scp ", StringComparison.Ordinal) || lower.Contains("ssh ", StringComparison.Ordinal)) &&
            lower.Contains(" -i ", StringComparison.Ordinal))
        {
            return null;
        }

        var hasExfilTool = ExfilCommandNeedles.Any(n => lower.Contains(n, StringComparison.Ordinal));
        if (!hasExfilTool) return null;

        // Require an explicit upload/POST/pipe indicator so harmless scripts mentioning key names never false-positive
        var hasUploadIntent = ExfilUploadIndicators.Any(u => lower.Contains(u, StringComparison.Ordinal));
        if (!hasUploadIntent) return null;

        var matchedTarget = SensitiveTargetNeedles.FirstOrDefault(t => lower.Contains(t, StringComparison.Ordinal));
        if (matchedTarget is null) return null;

        return new LocalHeuristicMatch(
            Indicator: $"dlp:exfil:{processName.ToLowerInvariant()}",
            PolicyCategory: "security:spyware",
            Reason: $"Data Protection (DLP) flagged {processName} attempting to upload sensitive file/store ('{matchedTarget}') over network.",
            Confidence: 0.85);
    }

    public static IReadOnlyList<DataProtectionFinding> ScanDirectoryForSecrets(string rootPath, int maxFiles = 1500)
    {
        var findings = new List<DataProtectionFinding>();
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return findings;
        }

        var scanned = 0;
        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0 && scanned < maxFiles && findings.Count < 100)
        {
            var dir = stack.Pop();
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (!string.IsNullOrWhiteSpace(name) && !SkippedDirectories.Contains(name))
                {
                    stack.Push(sub);
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (scanned >= maxFiles || findings.Count >= 100) break;

                var fileName = Path.GetFileName(file);
                var ext = Path.GetExtension(file);
                var isDotEnv = fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase) &&
                               !fileName.EndsWith(".example", StringComparison.OrdinalIgnoreCase) &&
                               !fileName.EndsWith(".sample", StringComparison.OrdinalIgnoreCase) &&
                               !fileName.EndsWith(".template", StringComparison.OrdinalIgnoreCase);

                if (!isDotEnv && !ScannableExtensions.Contains(ext))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || info.Length == 0 || info.Length > 256 * 1024)
                    {
                        continue;
                    }

                    scanned++;
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    var rel = Path.GetRelativePath(rootPath, file);
                    var hits = ScanText(text, rel);
                    findings.AddRange(hits);
                }
                catch
                {
                    // Skip unreadable files cleanly.
                }
            }
        }

        return findings;
    }

    /// <summary>
    /// Privacy-preserving Have I Been Pwned k-anonymity check.
    /// Computes SHA-1 locally and sends ONLY the 5-character hex prefix (+ Add-Padding: true).
    /// The password/secret never leaves the device and is never logged.
    /// </summary>
    public static async Task<BreachExposureResult> CheckPasswordExposureAsync(
        HttpClient http,
        string secretOrPassword,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(secretOrPassword))
        {
            return new BreachExposureResult(false, false, 0, "Enter a password or token to check anonymously.");
        }

#pragma warning disable CA5350 // HIBP k-anonymity range API protocol mandates 5-char SHA-1 prefix
        var hashHex = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(secretOrPassword)));
#pragma warning restore CA5350
        var prefix = hashHex[..5];
        var suffix = hashHex[5..];

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.pwnedpasswords.com/range/{prefix}");
            req.Headers.TryAddWithoutValidation("Add-Padding", "true");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new BreachExposureResult(false, false, 0, $"Breach check service unavailable (HTTP {(int)resp.StatusCode}).");
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            foreach (var rawLine in body.Split('\n'))
            {
                var line = rawLine.Trim();
                var sep = line.IndexOf(':');
                if (sep <= 0) continue;
                var candidateSuffix = line[..sep].Trim();
                if (string.Equals(candidateSuffix, suffix, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line[(sep + 1)..].Trim(), out var count) &&
                    count > 0)
                {
                    return new BreachExposureResult(
                        true,
                        true,
                        count,
                        $"EXPOSED in {count:N0} known public data breach(es). Rotate this password/key immediately!");
                }
            }

            return new BreachExposureResult(
                true,
                false,
                0,
                "Clean — not found in any known public breach corpus (checked anonymously via 5-char k-anonymity prefix).");
        }
        catch
        {
            return new BreachExposureResult(false, false, 0, "Unable to reach HIBP k-anonymity API (offline or blocked).");
        }
    }
}
