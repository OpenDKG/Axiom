// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;

namespace Axiom.Presentation;

public sealed record LocalHeuristicMatch(
    string Indicator,
    string PolicyCategory,
    string Reason,
    double Confidence);

/// <summary>
/// Lightweight, zero-AV-bloat local heuristic detector for Axiom.
/// Detects suspicious DGA/punycode domains, crypto/brand phishing lookalikes,
/// and suspicious temporary-directory outbound raw-IP activity so Axiom can surface
/// novel local FLAG signals and push them to ThreatBridge for community verification.
/// </summary>
public static class LocalThreatHeuristics
{
    private static readonly string[] SuspiciousTlds =
    [
        ".xyz", ".top", ".click", ".tk", ".ml", ".gq", ".cf", ".zip", ".mov", ".rest", ".buzz", ".work",
    ];

    private static readonly (string Brand, string[] OfficialRoots)[] ProtectedBrands =
    [
        ("metamask", ["metamask.io"]),
        ("phantom", ["phantom.app"]),
        ("ledger", ["ledger.com"]),
        ("trezor", ["trezor.io"]),
        ("binance", ["binance.com", "binance.us"]),
        ("coinbase", ["coinbase.com"]),
        ("kraken", ["kraken.com"]),
        ("exodus", ["exodus.com"]),
        ("trustwallet", ["trustwallet.com"]),
        ("uniswap", ["uniswap.org"]),
        ("paypal", ["paypal.com"]),
        ("microsoft", ["microsoft.com", "live.com", "office.com", "azure.com"]),
    ];

    private static readonly string[] PhishKeywords =
    [
        "verify", "login", "wallet", "airdrop", "claim", "recover", "seed", "sync", "unlock", "support", "secure", "update",
    ];

    private static readonly string[] TempPathMarkers =
    [
        @"\temp\", "/tmp/", @"\downloads\", "/downloads/", @"\appdata\local\temp\",
    ];

    private static readonly HashSet<string> KnownLegitimateRawIpApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "telegram.exe", "telegram", "discord.exe", "discord", "code.exe", "spotify.exe",
        "slack.exe", "zoom.exe", "steam.exe", "chrome.exe", "msedge.exe", "firefox.exe",
        "brave.exe", "teams.exe", "whatsapp.exe", "signal.exe", "viber.exe", "skype.exe",
    };

    private static readonly ConcurrentDictionary<string, DateTimeOffset> Cooldown = new(StringComparer.OrdinalIgnoreCase);

    public static LocalHeuristicMatch? EvaluateIndicator(string? rawIndicator, string? processPath = null)
    {
        var raw = (rawIndicator ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var domain = ExtractDomain(raw);
        if (!string.IsNullOrWhiteSpace(domain))
        {
            var phish = CheckBrandPhishing(domain);
            if (phish is not null)
            {
                return phish;
            }

            var dga = CheckDgaOrPunycode(domain);
            if (dga is not null)
            {
                return dga;
            }
        }

        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var staging = CheckSuspiciousTempOutbound(raw, processPath);
            if (staging is not null)
            {
                return staging;
            }
        }

        return null;
    }

    /// <summary>
    /// ClickFix / Script Guard &amp; Anti-Infostealer command-line heuristic.
    /// Flags encoded PowerShell, mshta/certutil remote payloads, curl|bash pipes,
    /// and unauthorized access to browser credential stores or crypto wallets.
    /// </summary>
    public static LocalHeuristicMatch? EvaluateCommandLine(string? commandLine, string? processName = null)
    {
        var cmd = (commandLine ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cmd))
        {
            return null;
        }

        var lower = cmd.ToLowerInvariant();
        var proc = (processName ?? string.Empty).Trim().ToLowerInvariant();

        // ClickFix / encoded PowerShell / LOLBins
        if ((lower.Contains("powershell", StringComparison.Ordinal) || proc.Contains("powershell", StringComparison.Ordinal) || proc == "pwsh") &&
            (lower.Contains(" -enc ", StringComparison.Ordinal) ||
             lower.Contains(" -encodedcommand ", StringComparison.Ordinal) ||
             lower.Contains("frombase64string", StringComparison.Ordinal) ||
             (lower.Contains("downloadstring", StringComparison.Ordinal) && lower.Contains("iex", StringComparison.Ordinal))))
        {
            return new LocalHeuristicMatch(
                "ioc:script:clickfix-powershell-encoded",
                "security:malware",
                "Encoded or in-memory PowerShell download/execution (ClickFix pattern)",
                0.86);
        }

        if ((lower.Contains("mshta", StringComparison.Ordinal) && (lower.Contains("http://", StringComparison.Ordinal) || lower.Contains("https://", StringComparison.Ordinal))) ||
            (lower.Contains("certutil", StringComparison.Ordinal) && lower.Contains("-urlcache", StringComparison.Ordinal)))
        {
            return new LocalHeuristicMatch(
                "ioc:script:lolbin-remote-fetch",
                "security:malware",
                "Suspicious LOLBin remote payload execution (mshta/certutil)",
                0.84);
        }

        if ((lower.Contains("curl ", StringComparison.Ordinal) || lower.Contains("wget ", StringComparison.Ordinal)) &&
            (lower.Contains("| sh", StringComparison.Ordinal) || lower.Contains("| bash", StringComparison.Ordinal) || lower.Contains("|sh", StringComparison.Ordinal) || lower.Contains("|bash", StringComparison.Ordinal)))
        {
            return new LocalHeuristicMatch(
                "ioc:script:remote-pipe-shell",
                "security:malware",
                "Remote script piped directly into shell (curl/wget | sh)",
                0.80);
        }

        // Anti-Ransomware: shadow-copy / backup / recovery destruction commands
        if ((lower.Contains("vssadmin", StringComparison.Ordinal) &&
             (lower.Contains("delete shadows", StringComparison.Ordinal) || lower.Contains("resize shadowstorage", StringComparison.Ordinal))) ||
            (lower.Contains("wmic", StringComparison.Ordinal) && lower.Contains("shadowcopy", StringComparison.Ordinal) && lower.Contains("delete", StringComparison.Ordinal)) ||
            (lower.Contains("wbadmin", StringComparison.Ordinal) && lower.Contains("delete", StringComparison.Ordinal) &&
             (lower.Contains("catalog", StringComparison.Ordinal) || lower.Contains("systemstatebackup", StringComparison.Ordinal))) ||
            (lower.Contains("bcdedit", StringComparison.Ordinal) &&
             (lower.Contains("recoveryenabled no", StringComparison.Ordinal) || lower.Contains("ignoreallfailures", StringComparison.Ordinal))))
        {
            return new LocalHeuristicMatch(
                "ioc:behavior:ransomware-shadow-deletion",
                "security:ransomware",
                "Ransomware backup/shadow-copy destruction command detected",
                0.96);
        }

        // Anti-Infostealer: non-browser process targeting credential stores or crypto wallets
        var isBrowser = proc is "chrome" or "chrome.exe" or "msedge" or "msedge.exe" or "brave" or "brave.exe" or "firefox" or "firefox.exe";
        if (!isBrowser &&
            (lower.Contains("login data", StringComparison.Ordinal) ||
             lower.Contains("nkbihfbeogaeaoehlefnkodbefgpgknn", StringComparison.Ordinal) ||
             lower.Contains("bfnaelmomeimhlpmgjnjophhpkkoljpa", StringComparison.Ordinal) ||
             lower.Contains("exodus.wallet", StringComparison.Ordinal)))
        {
            return new LocalHeuristicMatch(
                "ioc:behavior:infostealer-wallet-or-browser-store",
                "security:spyware",
                "Non-browser process targeting browser credentials or crypto wallet store",
                0.85);
        }

        return null;
    }

    /// <summary>
    /// Ensures each novel heuristic indicator is pushed to ThreatBridge at most once per 6 hours.
    /// </summary>
    public static bool TryClaimPushSlot(string indicator)
    {
        var now = DateTimeOffset.UtcNow;
        if (Cooldown.TryGetValue(indicator, out var until) && until > now)
        {
            return false;
        }

        Cooldown[indicator] = now.AddHours(6);
        return true;
    }

    private static string? ExtractDomain(string raw)
    {
        var val = raw;
        if (val.StartsWith("ioc:domain:", StringComparison.OrdinalIgnoreCase))
        {
            val = val["ioc:domain:".Length..];
        }
        else if (val.StartsWith("ioc:url:", StringComparison.OrdinalIgnoreCase))
        {
            val = val["ioc:url:".Length..];
        }
        else if (val.StartsWith("dep:", StringComparison.OrdinalIgnoreCase) ||
                 val.StartsWith("ioc:hash:", StringComparison.OrdinalIgnoreCase) ||
                 val.StartsWith("ioc:ip:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (val.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate(val, UriKind.Absolute, out var uri))
        {
            return uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        }

        var slash = val.IndexOf('/');
        if (slash > 0)
        {
            val = val[..slash];
        }

        val = val.Trim().TrimEnd('.').ToLowerInvariant();
        return val.Contains('.') && !IPAddress.TryParse(val, out _) ? val : null;
    }

    private static LocalHeuristicMatch? CheckBrandPhishing(string domain)
    {
        foreach (var (brand, officialRoots) in ProtectedBrands)
        {
            if (!domain.Contains(brand, StringComparison.Ordinal))
            {
                continue;
            }

            var isOfficial = officialRoots.Any(root =>
                string.Equals(domain, root, StringComparison.Ordinal) ||
                domain.EndsWith("." + root, StringComparison.Ordinal));
            if (isOfficial)
            {
                continue;
            }

            var hasKeyword = PhishKeywords.Any(k => domain.Contains(k, StringComparison.Ordinal));
            var hasSuspiciousTld = SuspiciousTlds.Any(tld => domain.EndsWith(tld, StringComparison.Ordinal));
            if (hasKeyword || hasSuspiciousTld)
            {
                return new LocalHeuristicMatch(
                    $"ioc:domain:{domain}",
                    "security:phishing",
                    $"Lookalike {brand} phishing domain detected by local heuristic",
                    hasKeyword && hasSuspiciousTld ? 0.88 : 0.74);
            }
        }

        return null;
    }

    private static LocalHeuristicMatch? CheckDgaOrPunycode(string domain)
    {
        var hasSuspiciousTld = SuspiciousTlds.Any(tld => domain.EndsWith(tld, StringComparison.Ordinal));
        if (domain.Contains("xn--", StringComparison.Ordinal) && hasSuspiciousTld)
        {
            return new LocalHeuristicMatch(
                $"ioc:domain:{domain}",
                "security:phishing",
                "Punycode (IDN homograph) domain on high-risk TLD",
                0.76);
        }

        var firstLabel = domain.Split('.')[0];
        if (firstLabel.Length >= 16 && hasSuspiciousTld)
        {
            var entropy = ShannonEntropy(firstLabel);
            if (entropy >= 3.85)
            {
                return new LocalHeuristicMatch(
                    $"ioc:domain:{domain}",
                    "security:malware",
                    $"High-entropy DGA-like domain (entropy {entropy:F2}) on high-risk TLD",
                    0.72);
            }
        }

        return null;
    }

    private static LocalHeuristicMatch? CheckSuspiciousTempOutbound(string rawIndicator, string processPath)
    {
        var normPath = processPath.ToLowerInvariant();
        var fileName = Path.GetFileName(normPath);
        if (!string.IsNullOrEmpty(fileName) && KnownLegitimateRawIpApps.Contains(fileName))
        {
            return null;
        }

        var inTemp = TempPathMarkers.Any(m => normPath.Contains(m, StringComparison.Ordinal));
        if (!inTemp)
        {
            return null;
        }

        var candidate = rawIndicator.StartsWith("ioc:ip:", StringComparison.OrdinalIgnoreCase)
            ? rawIndicator["ioc:ip:".Length..]
            : rawIndicator;

        if (IPAddress.TryParse(candidate, out var ip) && !IPAddress.IsLoopback(ip) && !IsPrivateIp(ip) && !IsKnownLegitimateServiceIp(ip))
        {
            return new LocalHeuristicMatch(
                $"ioc:ip:{ip}",
                "security:malware",
                $"Executable in temporary/downloads folder contacted external raw IP {ip}",
                0.70);
        }

        return null;
    }

    private static bool IsKnownLegitimateServiceIp(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        // Official Telegram DC ranges (149.154.160.0/20, 91.108.4.0/22, 91.108.56.0/22)
        if (b[0] == 149 && b[1] == 154 && b[2] >= 160 && b[2] <= 175) return true;
        if (b[0] == 91 && b[1] == 108 && ((b[2] >= 4 && b[2] <= 7) || (b[2] >= 56 && b[2] <= 59))) return true;
        return false;
    }

    private static bool IsPrivateIp(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4)
        {
            return false;
        }

        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254);
    }

    private static double ShannonEntropy(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return 0;
        }

        var counts = new Dictionary<char, int>();
        foreach (var ch in input)
        {
            counts[ch] = counts.TryGetValue(ch, out var c) ? c + 1 : 1;
        }

        double entropy = 0;
        var len = (double)input.Length;
        foreach (var count in counts.Values)
        {
            var p = count / len;
            entropy -= p * Math.Log2(p);
        }

        return entropy;
    }
}
