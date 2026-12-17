// SPDX-License-Identifier: GPL-3.0-or-later
using Axiom.Presentation;
using Xunit;

namespace Axiom.Presentation.Tests;

public sealed class ThreatBridgeModeStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "axiom-tb-mode-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Defaults_to_audit_mode_and_online_when_config_is_missing_or_corrupt()
    {
        var store = new ThreatBridgeModeStore(_tempDir);
        Assert.Equal(ThreatBridgeModeStore.AuditMode, store.GetMode());

        Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
        File.WriteAllText(store.ConfigPath, "{not valid json");
        Assert.Equal(ThreatBridgeModeStore.AuditMode, store.GetMode());
    }

    [Fact]
    public void Persists_block_mode_and_strict_offline_mode_and_rejects_invalid_modes()
    {
        var prevEnv = Environment.GetEnvironmentVariable("AXIOM_OFFLINE");
        try
        {
            Environment.SetEnvironmentVariable("AXIOM_OFFLINE", null);
            var store = new ThreatBridgeModeStore(_tempDir);

            Assert.False(store.GetOfflineMode());
            Assert.False(store.SetMode("invalid-mode"));
            Assert.True(store.SetMode(ThreatBridgeModeStore.BlockMode));
            Assert.Equal(ThreatBridgeModeStore.BlockMode, store.GetMode());

            Assert.True(store.SetOfflineMode(true));
            Assert.True(store.GetOfflineMode());
            Assert.Equal(ThreatBridgeModeStore.BlockMode, store.GetMode());

            // Reload from disk with a fresh instance.
            var reloaded = new ThreatBridgeModeStore(_tempDir);
            Assert.Equal(ThreatBridgeModeStore.BlockMode, reloaded.GetMode());
            Assert.True(reloaded.GetOfflineMode());

            // Environment variable overrides persisted false.
            Assert.True(reloaded.SetOfflineMode(false));
            Assert.False(reloaded.GetOfflineMode());
            Environment.SetEnvironmentVariable("AXIOM_OFFLINE", "1");
            Assert.True(reloaded.GetOfflineMode());
        }
        finally
        {
            Environment.SetEnvironmentVariable("AXIOM_OFFLINE", prevEnv);
        }
    }
}
