// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Axiom.Presentation;

namespace Axiom.UI.Avalonia;

/// <summary>
/// Dedicated system-wide Threat Shield page powered by ThreatBridge (Bloom + Cloudflare Thin Relay).
/// Separate from AI Protection (Blackbox) and DNS Privacy Shield (ads/trackers).
/// </summary>
public sealed partial class ThreatShieldPageViewModel : PageViewModel, IDisposable
{
    private readonly ThreatBridgeModeStore _modeStore;
    private readonly HttpClient _http;
    private readonly string _relayBaseUrl;
    private string _mode;

    [ObservableProperty]
    private string _statusBadge = "CHECKING";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isChecking = true;

    [ObservableProperty]
    private string _statusSummary = "Checking ThreatBridge Thin Relay and Bloom index…";

    [ObservableProperty]
    private string _corpusDetail = "258k+ open-license indicators · ~309 KB local Bloom filter (~0.01 ms local check)";

    [ObservableProperty]
    private string _lookupInput = string.Empty;

    [ObservableProperty]
    private string _lookupResult = string.Empty;

    [ObservableProperty]
    private bool _hasLookupResult;

    public ThreatShieldPageViewModel(ThreatBridgeModeStore? modeStore = null)
        : base("Threat Shield", "Cloud threat intelligence for malware, phishing, spyware & packages", "T")
    {
        _modeStore = modeStore ?? new ThreatBridgeModeStore();
        _mode = _modeStore.GetMode();
        _relayBaseUrl = (Environment.GetEnvironmentVariable("THREATBRIDGE_URL")
            ?? Environment.GetEnvironmentVariable("THREATBRIDGE_RELAY_URL")
            ?? ThreatBridgeModeStore.DefaultRelayBaseUrl).Trim().TrimEnd('/');

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(4),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Axiom-ThreatBridge/0.1");

        _ = RefreshStatusAsync();
    }

    public string RelayEndpoint => _relayBaseUrl;

    public string Mode => _mode;

    public bool IsAuditMode => string.Equals(_mode, ThreatBridgeModeStore.AuditMode, StringComparison.OrdinalIgnoreCase);

    public bool IsBlockMode => string.Equals(_mode, ThreatBridgeModeStore.BlockMode, StringComparison.OrdinalIgnoreCase);

    public string ModeBadge => IsBlockMode ? "BLOCK" : "AUDIT";

    public string ModeDescription => IsBlockMode
        ? "Enforcing: matched malware packages, phishing domains, spyware & malicious hashes are actively blocked."
        : "Audit (Alert Only): matched threats are logged and surfaced without blocking traffic or installs.";

    public bool IsDisconnected => !IsConnected && !IsChecking;

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(IsDisconnected));

    partial void OnIsCheckingChanged(bool value) => OnPropertyChanged(nameof(IsDisconnected));

    [RelayCommand]
    private void SetAuditMode() => ApplyMode(ThreatBridgeModeStore.AuditMode);

    [RelayCommand]
    private void SetBlockMode() => ApplyMode(ThreatBridgeModeStore.BlockMode);

    [RelayCommand]
    private async Task RefreshStatusAsync()
    {
        IsChecking = true;
        StatusBadge = "CHECKING";
        try
        {
            using var healthResp = await _http.GetAsync($"{_relayBaseUrl}/v1/health").ConfigureAwait(true);
            if (!healthResp.IsSuccessStatusCode)
            {
                IsConnected = false;
                StatusBadge = "OFFLINE";
                StatusSummary = $"ThreatBridge relay unreachable (HTTP {(int)healthResp.StatusCode}).";
                return;
            }

            var healthText = await healthResp.Content.ReadAsStringAsync().ConfigureAwait(true);
            using var healthDoc = JsonDocument.Parse(healthText);
            var ok = healthDoc.RootElement.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
            IsConnected = ok;
            StatusBadge = ok ? "RUNNING" : "DEGRADED";
            StatusSummary = ok
                ? $"Connected to {_relayBaseUrl} — 99.9% of clean lookups resolve locally via Bloom filter."
                : "Relay responded with degraded status.";

            using var idxResp = await _http.GetAsync($"{_relayBaseUrl}/v1/index/index.json").ConfigureAwait(true);
            if (idxResp.IsSuccessStatusCode)
            {
                var idxText = await idxResp.Content.ReadAsStringAsync().ConfigureAwait(true);
                using var idxDoc = JsonDocument.Parse(idxText);
                var count = idxDoc.RootElement.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
                var bytes = idxDoc.RootElement.TryGetProperty("bloom", out var b) && b.TryGetProperty("bytes", out var by)
                    ? by.GetInt32()
                    : 0;
                if (count > 0)
                {
                    CorpusDetail = $"{count:N0} active open threats · Bloom {(bytes / 1024.0):F0} KB · ~0.01 ms local negative lookup";
                }
            }
        }
        catch
        {
            IsConnected = false;
            StatusBadge = "OFFLINE";
            StatusSummary = $"Unable to reach {_relayBaseUrl}. Local cache remains fail-open.";
        }
        finally
        {
            IsChecking = false;
        }
    }

    [RelayCommand]
    private async Task CheckIndicatorAsync()
    {
        var query = (LookupInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        HasLookupResult = true;
        LookupResult = "Checking…";
        try
        {
            var url = $"{_relayBaseUrl}/v1/check?indicator={Uri.EscapeDataString(query)}";
            using var resp = await _http.GetAsync(url).ConfigureAwait(true);
            if (!resp.IsSuccessStatusCode)
            {
                LookupResult = $"Relay error (HTTP {(int)resp.StatusCode}).";
                return;
            }

            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(true);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var verdict = root.TryGetProperty("verdict", out var v) ? (v.GetString() ?? "unknown") : "unknown";
            var source = root.TryGetProperty("source", out var s) ? s.GetString() : null;
            var category = root.TryGetProperty("policy_category", out var cat) ? cat.GetString() : null;
            if (string.Equals(verdict, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                LookupResult = $"CLEAN / UNKNOWN — no active ThreatBridge match for '{query}'.";
            }
            else
            {
                var action = IsBlockMode && string.Equals(verdict, "block", StringComparison.OrdinalIgnoreCase)
                    ? "ENFORCING BLOCK"
                    : "AUDIT ALERT";
                LookupResult = $"{verdict.ToUpperInvariant()} ({action}) · source: {source ?? "threatbridge"} · category: {category ?? "security:malware"}";
            }
        }
        catch
        {
            LookupResult = "Lookup failed — ThreatBridge relay is unreachable.";
        }
    }

    [RelayCommand]
    private void OpenThreatGraph()
    {
        var url = _modeStore.BuildGraphUrl(_relayBaseUrl);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", url) { UseShellExecute = false });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });
            }
        }
        catch
        {
            // Ignore browser launch failures on headless systems.
        }
    }

    private void ApplyMode(string mode)
    {
        if (!_modeStore.SetMode(mode))
        {
            return;
        }

        _mode = mode;
        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(IsAuditMode));
        OnPropertyChanged(nameof(IsBlockMode));
        OnPropertyChanged(nameof(ModeBadge));
        OnPropertyChanged(nameof(ModeDescription));
    }

    public void Dispose() => _http.Dispose();
}
