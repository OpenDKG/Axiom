// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Text;
using System.Text.Json;

namespace Axiom.Presentation;

/// <summary>
/// Cross-platform (Windows, macOS, Linux) persistence for ThreatBridge's
/// system-wide threat intelligence mode (<c>audit</c> or <c>block</c>).
/// Separate from Blackbox AI Agent Protection.
/// </summary>
public sealed class ThreatBridgeModeStore
{
    public const string DefaultRelayBaseUrl = "https://threatbridge-thin-relay.opendkg.workers.dev";
    public const string AuditMode = "audit";
    public const string BlockMode = "block";

    public ThreatBridgeModeStore(string? localAppData = null)
    {
        var baseDir = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local",
                "share");
        }

        ConfigPath = Path.Combine(baseDir, "Axiom", "threatbridge-mode.json");
    }

    public string ConfigPath { get; }

    public string GetMode()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return AuditMode;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            if (doc.RootElement.TryGetProperty("mode", out var prop))
            {
                var value = (prop.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                if (value is AuditMode or BlockMode)
                {
                    return value;
                }
            }

            return AuditMode;
        }
        catch
        {
            return AuditMode;
        }
    }

    public bool GetOfflineMode()
    {
        var env = Environment.GetEnvironmentVariable("AXIOM_OFFLINE");
        if (string.Equals(env, "1", StringComparison.Ordinal) ||
            string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            if (!File.Exists(ConfigPath))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            if (doc.RootElement.TryGetProperty("offlineMode", out var prop) &&
                prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return prop.GetBoolean();
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public bool SetOfflineMode(bool offline)
    {
        return SaveConfig(GetMode(), offline);
    }

    public bool SetMode(string mode)
    {
        var normalized = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not (AuditMode or BlockMode))
        {
            return false;
        }

        return SaveConfig(normalized, GetOfflineMode());
    }

    private bool SaveConfig(string mode, bool offlineMode)
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(new
            {
                mode,
                offlineMode,
                updatedUtc = DateTimeOffset.UtcNow.ToString("O"),
            });
            File.WriteAllText(ConfigPath, json + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string BuildGraphUrl(string? baseUrl = null)
    {
        var raw = (baseUrl
            ?? Environment.GetEnvironmentVariable("THREATBRIDGE_URL")
            ?? Environment.GetEnvironmentVariable("THREATBRIDGE_RELAY_URL")
            ?? DefaultRelayBaseUrl).Trim().TrimEnd('/');
        var mode = GetMode();
        return $"{raw}/graph?mode={mode}";
    }
}
