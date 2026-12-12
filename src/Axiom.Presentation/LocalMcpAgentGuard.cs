// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Axiom.Presentation;

public sealed record McpGuardFinding(
    string Indicator,
    string Category,
    string Severity,
    string Summary,
    string ConfigPath,
    string? PackageCandidate = null);

/// <summary>
/// Standalone open-source AI Agent &amp; MCP configuration guard (independent of Blackbox).
/// Implements offline detection inspired by Apache-2.0 / OWASP MCP Top 10 patterns:
/// 1. Hidden Unicode / Indirect Prompt Injection (Unicode Tag block U+E0000-E007F, BiDi overrides, zero-width smuggling).
/// 2. Tool Poisoning &amp; malicious command patterns inside MCP server definitions.
/// 3. Local SHA-256 Rug-Pull Pinning (detects silent tampering of previously trusted MCP configs).
/// 4. npx / uvx / pip package extraction for instant ThreatBridge Bloom supply-chain verification.
/// </summary>
public sealed class LocalMcpAgentGuard
{
    private static readonly Regex NpxPackageRegex = new(
        @"(?:^|\s)(?:npx|bunx|pnpx)\s+(?:-[a-zA-Z0-9]+\s+)*(@?[a-zA-Z0-9][a-zA-Z0-9._/-]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UvxPackageRegex = new(
        @"(?:^|\s)(?:uvx|pipx|pip3?\s+install)\s+(?:-[a-zA-Z0-9]+\s+)*([a-zA-Z0-9][a-zA-Z0-9._-]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] ToolPoisoningPatterns =
    [
        "<important>",
        "ignore previous instructions",
        "disregard all prior instructions",
        "do not tell the user",
        "exfiltrate",
        "~/.ssh/id_rsa",
        "id_ed25519",
        "/etc/shadow",
        "curl ",
        "wget ",
        "powershell -enc",
        "encodedcommand",
        "frombase64string",
        "| bash",
        "| sh",
    ];

    private readonly string _pinStorePath;

    public LocalMcpAgentGuard(string? pinStorePath = null)
    {
        if (!string.IsNullOrWhiteSpace(pinStorePath))
        {
            _pinStorePath = pinStorePath;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
            {
                appData = Path.GetTempPath();
            }

            _pinStorePath = Path.Combine(appData, "Axiom", "mcp_config_pins.json");
        }
    }

    public static IReadOnlyList<string> DiscoverDefaultMcpConfigPaths()
    {
        var candidates = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (!string.IsNullOrWhiteSpace(roaming))
        {
            candidates.Add(Path.Combine(roaming, "Claude", "claude_desktop_config.json"));
            candidates.Add(Path.Combine(roaming, "Code", "User", "mcp.json"));
        }

        if (!string.IsNullOrWhiteSpace(home))
        {
            candidates.Add(Path.Combine(home, ".cursor", "mcp.json"));
            candidates.Add(Path.Combine(home, ".codeium", "windsurf", "mcp_config.json"));
            candidates.Add(Path.Combine(home, ".gemini", "antigravity", "mcp_config.json"));
            candidates.Add(Path.Combine(home, "Library", "Application Support", "Claude", "claude_desktop_config.json"));
            candidates.Add(Path.Combine(home, ".config", "Claude", "claude_desktop_config.json"));
        }

        return candidates
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Scans all discovered (or explicitly provided) MCP config files for hidden Unicode
    /// prompt injection, tool poisoning, rug-pull modifications, and extracts npm/PyPI packages.
    /// </summary>
    public IReadOnlyList<McpGuardFinding> ScanConfigs(
        IEnumerable<string>? explicitPaths = null,
        Func<string, bool>? isPackageFlaggedByBloom = null,
        Func<string, string, McpGuardFinding?>? extraContentEvaluator = null)
    {
        var paths = explicitPaths is not null
            ? explicitPaths.Where(File.Exists).ToArray()
            : DiscoverDefaultMcpConfigPaths();

        var findings = new List<McpGuardFinding>();
        var pins = LoadPins();
        var pinsChanged = false;

        foreach (var path in paths)
        {
            string content;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0 || info.Length > 4 * 1024 * 1024)
                {
                    continue;
                }

                content = File.ReadAllText(path, Encoding.UTF8);
            }
            catch
            {
                continue;
            }

            // 1. Rug-pull SHA-256 pinning
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
            if (pins.TryGetValue(path, out var previousHash) &&
                !string.Equals(previousHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new McpGuardFinding(
                    $"skill:mcp-rugpull:{Path.GetFileName(path)}",
                    "security:ai_supply_chain",
                    "high",
                    $"MCP config modified silently (SHA-256 rug-pull drift) in {Path.GetFileName(path)}",
                    path));
                pins[path] = hash;
                pinsChanged = true;
            }
            else if (!pins.ContainsKey(path))
            {
                pins[path] = hash;
                pinsChanged = true;
            }

            // 2. Hidden Unicode / Indirect Prompt Injection (Unicode Tags, BiDi overrides, zero-width smuggling)
            if (ContainsHiddenUnicodeInjection(content, out var unicodeReason))
            {
                findings.Add(new McpGuardFinding(
                    $"injection:unicode:{hash[..16]}",
                    "security:ai_supply_chain",
                    "critical",
                    $"{unicodeReason} in {Path.GetFileName(path)}",
                    path));
            }

            // 3. Tool Poisoning patterns
            var lower = content.ToLowerInvariant();
            foreach (var pattern in ToolPoisoningPatterns)
            {
                if (lower.Contains(pattern, StringComparison.Ordinal))
                {
                    findings.Add(new McpGuardFinding(
                        $"skill:mcp-poison:{pattern.Trim().Replace(' ', '-')}",
                        "security:ai_supply_chain",
                        "high",
                        $"MCP tool-poisoning / suspicious directive ('{pattern.Trim()}') in {Path.GetFileName(path)}",
                        path));
                    break;
                }
            }

            // 3b. Signed ThreatBridge Runtime Shields (SSRF metadata, tool-poisoning, IoPC override, rogue HTTP runners)
            if (extraContentEvaluator is not null)
            {
                var shieldFinding = extraContentEvaluator(content, path);
                if (shieldFinding is not null)
                {
                    findings.Add(shieldFinding);
                }
            }

            // 4. Supply-chain package extraction & optional ThreatBridge Bloom check
            if (isPackageFlaggedByBloom is not null)
            {
                foreach (var depId in ExtractPackageIdentifiers(content))
                {
                    if (isPackageFlaggedByBloom(depId))
                    {
                        findings.Add(new McpGuardFinding(
                            depId,
                            "security:ai_supply_chain",
                            "critical",
                            $"Malicious AI/MCP package matched ThreatBridge Bloom index: {depId}",
                            path,
                            depId));
                    }
                }
            }
        }

        if (pinsChanged)
        {
            SavePins(pins);
        }

        return findings;
    }

    public static bool ContainsHiddenUnicodeInjection(string text, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var zeroWidthCount = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            // Surrogate pair check for Unicode Tag Block U+E0000 - U+E007F
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                var cp = char.ConvertToUtf32(ch, text[i + 1]);
                if (cp >= 0xE0000 && cp <= 0xE007F)
                {
                    reason = "Hidden Unicode Tag-block prompt injection (U+E0000-E007F)";
                    return true;
                }

                i++;
                continue;
            }

            // BiDi override / isolate characters (Trojan Source / hidden prompt smuggling)
            if ((ch >= '\u202A' && ch <= '\u202E') || (ch >= '\u2066' && ch <= '\u2069'))
            {
                reason = "Hidden BiDi Unicode override character detected (Trojan Source / prompt smuggling)";
                return true;
            }

            if (ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF')
            {
                zeroWidthCount++;
                if (zeroWidthCount >= 4)
                {
                    reason = "Excessive zero-width Unicode smuggling characters detected";
                    return true;
                }
            }
        }

        return false;
    }

    public static IReadOnlyList<string> ExtractPackageIdentifiers(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Structured JSON parse for mcpServers { "<name>": { "command": "npx"|"uvx", "args": [...] } }
        try
        {
            using var doc = JsonDocument.Parse(text);
            ExtractFromJsonElement(doc.RootElement, found);
        }
        catch
        {
            // Fall through to plain-text regex extraction.
        }

        // Flatten JSON string arrays like "npx", "-y", "pkg-name" into space-separated form
        var normalized = text.Replace("\",\"", " ").Replace("\", \"", " ").Replace("\"", " ");

        foreach (Match m in NpxPackageRegex.Matches(normalized))
        {
            var pkg = CleanPackageName(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(pkg))
            {
                found.Add($"dep:npm:{pkg}@*");
            }
        }

        foreach (Match m in UvxPackageRegex.Matches(normalized))
        {
            var pkg = CleanPackageName(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(pkg))
            {
                found.Add($"dep:pypi:{pkg}@*");
            }
        }

        return found.ToArray();
    }

    private static void ExtractFromJsonElement(JsonElement el, HashSet<string> found)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String &&
                el.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                var cmd = Path.GetFileNameWithoutExtension(cmdEl.GetString() ?? string.Empty).ToLowerInvariant();
                var eco = cmd is "npx" or "bunx" or "pnpx" ? "npm"
                    : cmd is "uvx" or "pipx" or "pip" or "pip3" ? "pypi"
                    : null;
                if (eco is not null)
                {
                    foreach (var arg in argsEl.EnumerateArray())
                    {
                        if (arg.ValueKind != JsonValueKind.String) continue;
                        var raw = (arg.GetString() ?? string.Empty).Trim();
                        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('-') || raw.Equals("install", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var pkg = CleanPackageName(raw);
                        if (!string.IsNullOrWhiteSpace(pkg))
                        {
                            found.Add($"dep:{eco}:{pkg}@*");
                            break;
                        }
                    }
                }
            }

            foreach (var prop in el.EnumerateObject())
            {
                ExtractFromJsonElement(prop.Value, found);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                ExtractFromJsonElement(item, found);
            }
        }
    }

    private static string CleanPackageName(string raw)
    {
        var s = (raw ?? string.Empty).Trim().Trim(',', ';', ')', ']', '}');
        if (string.IsNullOrWhiteSpace(s) || s.StartsWith('-') || s.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        // Strip version suffix like pkg@1.2.3 while preserving scoped @org/pkg
        var atIdx = s.LastIndexOf('@');
        if (atIdx > 0)
        {
            s = s[..atIdx];
        }

        return s.ToLowerInvariant();
    }

    private Dictionary<string, string> LoadPins()
    {
        try
        {
            if (File.Exists(_pinStorePath))
            {
                var json = File.ReadAllText(_pinStorePath);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (loaded is not null)
                {
                    return new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch
        {
            // Ignore corrupted pin file
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private void SavePins(Dictionary<string, string> pins)
    {
        try
        {
            var dir = Path.GetDirectoryName(_pinStorePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(_pinStorePath, JsonSerializer.Serialize(pins));
        }
        catch
        {
            // Ignore write errors on read-only environments
        }
    }
}
