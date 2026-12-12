// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using Axiom.Contracts;
using Axiom.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace Axiom.UI.Avalonia;

/// <summary>
/// About Axiom page: explains what Axiom is, its 7 core protection layers,
/// and how it defends your PC across Windows, macOS, and Linux.
/// </summary>
public sealed partial class AboutAxiomPageViewModel : PageViewModel
{
    public AboutAxiomPageViewModel(string versionText)
        : base("About Axiom", "Core protection architecture & how Axiom defends your PC", "S")
    {
        VersionText = string.IsNullOrWhiteSpace(versionText) ? "v1.8.x" : versionText;
    }

    public string VersionText { get; }

    public string ObservatoryUrl => $"{ThreatBridgeModeStore.DefaultRelayBaseUrl}/graph";

    [RelayCommand]
    private void OpenWebsite() => OpenUrl(ProjectLinks.Website);

    [RelayCommand]
    private void OpenRepository() => OpenUrl(ProjectLinks.Repository);

    [RelayCommand]
    private void OpenIssues() => OpenUrl(ProjectLinks.NewIssue);

    [RelayCommand]
    private void OpenObservatory() => OpenUrl(ObservatoryUrl);

    [RelayCommand]
    private void OpenSupport() => OpenUrl(ProjectLinks.Support);

    private static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", url);
            }
            else
            {
                Process.Start("xdg-open", url);
            }
        }
        catch
        {
            // Ignore browser launch failures on headless environments.
        }
    }
}
