// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Text.Json;
using Axiom.Presentation;
using Xunit;

namespace Axiom.UI.Avalonia.Tests;

public sealed class ThreatShieldZeroFpTests
{
    [Fact]
    public void TrustIndicator_removes_existing_hits_persists_across_reload_and_suppresses_future_hits()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "axiom-zerofp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ThreatShieldAuditStore(tempDir);
            store.RecordHit("ioc:ip:198.51.100.42", "security:malware", "FLAGGED", "Community Live Flag (Telegram.exe)", "Noise test");
            store.RecordHit("ioc:domain:real-bad.example", "security:phishing", "BLOCKED", "Cloud Relay", "Real threat");

            Assert.Equal(2, store.GetSnapshot().RecentHits.Count);

            var trusted = store.TrustIndicator("ioc:ip:198.51.100.42");
            Assert.True(trusted);
            Assert.True(store.IsTrusted("ioc:ip:198.51.100.42"));
            Assert.Equal(1, store.TrustedCount);
            Assert.Single(store.GetSnapshot().RecentHits);
            Assert.Equal("ioc:domain:real-bad.example", store.GetSnapshot().RecentHits[0].Indicator);

            // Future hits for the trusted indicator are suppressed
            store.RecordHit("ioc:ip:198.51.100.42", "security:malware", "FLAGGED", "Community Live Flag", "Should be ignored");
            Assert.Single(store.GetSnapshot().RecentHits);

            // Reload from disk verifies persistence
            var reloaded = new ThreatShieldAuditStore(tempDir);
            Assert.True(reloaded.IsTrusted("ioc:ip:198.51.100.42"));
            Assert.Equal(1, reloaded.TrustedCount);
            Assert.Single(reloaded.GetSnapshot().RecentHits);

            // Clearing trusted indicators allows recording again
            reloaded.ClearTrustedIndicators();
            Assert.Equal(0, reloaded.TrustedCount);
            Assert.False(reloaded.IsTrusted("ioc:ip:198.51.100.42"));
            reloaded.RecordHit("ioc:ip:198.51.100.42", "security:malware", "FLAGGED", "Manual", "Recorded after reset");
            Assert.Equal(2, reloaded.GetSnapshot().RecentHits.Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LoadExisting_auto_prunes_legacy_unclean_termination_spyware_noise()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "axiom-prune-" + Guid.NewGuid().ToString("N"));
        try
        {
            var axiomDir = Path.Combine(tempDir, "Axiom");
            Directory.CreateDirectory(axiomDir);
            var auditPath = Path.Combine(axiomDir, "threatshield-audit.jsonl");

            var noise = new ThreatShieldHitRecord(
                DateTimeOffset.UtcNow,
                "ioc:behavior:axiom-unclean-termination",
                "Spyware",
                "FLAGGED",
                "Tamper Sentinel",
                "Previous Axiom session terminated unexpectedly.");
            var legit = new ThreatShieldHitRecord(
                DateTimeOffset.UtcNow,
                "dep:npm:evil-pkg@1.0.0",
                "AI Supply Chain",
                "BLOCKED",
                "Cloud Relay",
                "Confirmed malicious package");

            var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            File.WriteAllLines(auditPath, [
                JsonSerializer.Serialize(noise, opts),
                JsonSerializer.Serialize(legit, opts),
            ]);

            var store = new ThreatShieldAuditStore(tempDir);
            var hits = store.GetSnapshot().RecentHits;
            Assert.Single(hits);
            Assert.Equal("dep:npm:evil-pkg@1.0.0", hits[0].Indicator);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
