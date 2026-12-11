// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Axiom.Presentation;

namespace Axiom.UI.Avalonia;

public sealed partial class SecurityPageViewModel
{
    private readonly ThreatBridgeModeStore _threatBridgeModeStore = new();
    private string? _threatBridgeModeCache;

    public string ThreatBridgeMode => _threatBridgeModeCache ??= _threatBridgeModeStore.GetMode();

    public bool IsThreatBridgeAudit =>
        string.Equals(ThreatBridgeMode, ThreatBridgeModeStore.AuditMode, StringComparison.OrdinalIgnoreCase);

    public bool IsThreatBridgeBlock =>
        string.Equals(ThreatBridgeMode, ThreatBridgeModeStore.BlockMode, StringComparison.OrdinalIgnoreCase);

    public string ThreatBridgeModeBadge => IsThreatBridgeBlock ? "BLOCK" : "AUDIT";

    public string ThreatBridgeModeDescription => IsThreatBridgeBlock
        ? "Enforcing: matched malware packages, phishing, spyware, trackers & ads are actively blocked."
        : "Audit (Alert Only): matched threats are logged and surfaced without blocking traffic or installs.";

    [RelayCommand]
    private void SetThreatBridgeAudit() => ApplyThreatBridgeMode(ThreatBridgeModeStore.AuditMode);

    [RelayCommand]
    private void SetThreatBridgeBlock() => ApplyThreatBridgeMode(ThreatBridgeModeStore.BlockMode);

    [RelayCommand]
    private void OpenThreatBridgeGraph()
    {
        var url = _threatBridgeModeStore.BuildGraphUrl();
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

    private void ApplyThreatBridgeMode(string mode)
    {
        if (!_threatBridgeModeStore.SetMode(mode))
        {
            return;
        }

        _threatBridgeModeCache = mode;
        OnPropertyChanged(nameof(ThreatBridgeMode));
        OnPropertyChanged(nameof(IsThreatBridgeAudit));
        OnPropertyChanged(nameof(IsThreatBridgeBlock));
        OnPropertyChanged(nameof(ThreatBridgeModeBadge));
        OnPropertyChanged(nameof(ThreatBridgeModeDescription));
    }
}
