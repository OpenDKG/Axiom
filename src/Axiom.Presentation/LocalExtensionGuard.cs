// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;

namespace Axiom.Presentation;

public sealed record ExtensionGuardFinding(
    string Indicator,
    string Category,
    string Severity,
    string Summary,
    string ExtensionPath);

/// <summary>
/// Lightweight, privacy-preserving local scanner for installed Browser (Chrome, Edge, Brave, Vivaldi)
/// and IDE (VS Code, Cursor, Windsurf) extension directories.
/// Reads ONLY extension folder names/IDs (never cookies, passwords, browsing history, or source code)
/// and matches them against cryptographically verified ThreatBridge Runtime Shields and bloom.bin.
/// </summary>
public sealed class LocalExtensionGuard
{
    public static IReadOnlyList<(string Browser, string ExtensionsDir)> DiscoverBrowserExtensionDirs()
    {
        var dirs = new List<(string, string)>();
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var userDataRoots = new List<(string Name, string Root)>();
        if (!string.IsNullOrWhiteSpace(localApp))
        {
            userDataRoots.Add(("Chrome", Path.Combine(localApp, "Google", "Chrome", "User Data")));
            userDataRoots.Add(("Edge", Path.Combine(localApp, "Microsoft", "Edge", "User Data")));
            userDataRoots.Add(("Brave", Path.Combine(localApp, "BraveSoftware", "Brave-Browser", "User Data")));
            userDataRoots.Add(("Vivaldi", Path.Combine(localApp, "Vivaldi", "User Data")));
        }

        if (!string.IsNullOrWhiteSpace(home))
        {
            userDataRoots.Add(("Chrome", Path.Combine(home, "Library", "Application Support", "Google", "Chrome")));
            userDataRoots.Add(("Edge", Path.Combine(home, "Library", "Application Support", "Microsoft Edge")));
            userDataRoots.Add(("Brave", Path.Combine(home, "Library", "Application Support", "BraveSoftware", "Brave-Browser")));
            userDataRoots.Add(("Vivaldi", Path.Combine(home, "Library", "Application Support", "Vivaldi")));
            userDataRoots.Add(("Chrome", Path.Combine(home, ".config", "google-chrome")));
            userDataRoots.Add(("Brave", Path.Combine(home, ".config", "BraveSoftware", "Brave-Browser")));
            userDataRoots.Add(("Vivaldi", Path.Combine(home, ".config", "vivaldi")));
        }

        foreach (var (name, root) in userDataRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var profileDir in Directory.EnumerateDirectories(root))
                {
                    var extDir = Path.Combine(profileDir, "Extensions");
                    if (Directory.Exists(extDir))
                    {
                        dirs.Add((name, extDir));
                    }
                }
            }
            catch
            {
                // Ignore inaccessible profile directories.
            }
        }

        return dirs;
    }

    public static IReadOnlyList<(string Ide, string ExtensionsDir)> DiscoverIdeExtensionDirs()
    {
        var dirs = new List<(string, string)>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return dirs;

        (string Name, string Path)[] candidates =
        [
            ("VS Code", Path.Combine(home, ".vscode", "extensions")),
            ("Cursor", Path.Combine(home, ".cursor", "extensions")),
            ("Windsurf", Path.Combine(home, ".windsurf", "extensions")),
        ];

        foreach (var (name, path) in candidates)
        {
            if (Directory.Exists(path))
            {
                dirs.Add((name, path));
            }
        }

        return dirs;
    }

    public IReadOnlyList<ExtensionGuardFinding> ScanInstalledExtensions(
        IReadOnlyCollection<string> maliciousBrowserIds,
        IReadOnlyCollection<string> maliciousIdeMarkers,
        Func<string, bool>? isFlaggedByBloom = null,
        IEnumerable<(string Browser, string ExtensionsDir)>? explicitBrowserDirs = null,
        IEnumerable<(string Ide, string ExtensionsDir)>? explicitIdeDirs = null)
    {
        var findings = new List<ExtensionGuardFinding>();
        var browserSet = new HashSet<string>(maliciousBrowserIds ?? [], StringComparer.OrdinalIgnoreCase);
        var ideMarkers = (maliciousIdeMarkers ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim().ToLowerInvariant())
            .ToArray();

        var browserDirs = explicitBrowserDirs ?? DiscoverBrowserExtensionDirs();
        foreach (var (browser, extRoot) in browserDirs)
        {
            if (!Directory.Exists(extRoot)) continue;
            try
            {
                foreach (var extDir in Directory.EnumerateDirectories(extRoot))
                {
                    var extId = Path.GetFileName(extDir).Trim().ToLowerInvariant();
                    if (extId.Length < 16 || extId.Length > 64) continue;

                    var canonicalId = $"ext:chrome:{extId}";
                    if (browserSet.Contains(extId) || (isFlaggedByBloom is not null && isFlaggedByBloom(canonicalId)))
                    {
                        findings.Add(new ExtensionGuardFinding(
                            canonicalId,
                            "security:browser_extension",
                            "critical",
                            $"Malicious {browser} browser extension detected ({extId}). Remove immediately in {browser} Extensions.",
                            extDir));
                    }
                }
            }
            catch
            {
                // Never disrupt ThreatShield on restricted filesystem paths.
            }
        }

        var ideDirs = explicitIdeDirs ?? DiscoverIdeExtensionDirs();
        foreach (var (ide, extRoot) in ideDirs)
        {
            if (!Directory.Exists(extRoot)) continue;
            try
            {
                foreach (var extDir in Directory.EnumerateDirectories(extRoot))
                {
                    var folderName = Path.GetFileName(extDir).Trim().ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(folderName)) continue;

                    var matchedMarker = ideMarkers.FirstOrDefault(m => folderName.Contains(m, StringComparison.Ordinal));
                    var canonicalId = $"ext:vscode:{folderName}";
                    if (matchedMarker is not null || (isFlaggedByBloom is not null && isFlaggedByBloom(canonicalId)))
                    {
                        findings.Add(new ExtensionGuardFinding(
                            matchedMarker is not null ? $"ext:vscode:{matchedMarker}" : canonicalId,
                            "security:ai_supply_chain",
                            "critical",
                            $"Malicious {ide} IDE extension detected ({folderName}). Uninstall immediately.",
                            extDir));
                    }
                }
            }
            catch
            {
                // Never disrupt ThreatShield on restricted filesystem paths.
            }
        }

        return findings;
    }
}
