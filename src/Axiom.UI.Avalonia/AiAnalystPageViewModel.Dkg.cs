// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Axiom.Contracts.Ai;
using Axiom.Contracts.Blackbox;
using Axiom.Contracts.Dkg;

namespace Axiom.UI.Avalonia;

public sealed partial class AiAnalystPageViewModel
{
    [ObservableProperty]
    private string _dkgContextGraphId = "axiom-security-memory";

    [ObservableProperty]
    private string _dkgMemoryStatusText = "Opt-in DKG Working Memory saves only the finding you explicitly select.";

    [ObservableProperty]
    private string? _lastDkgAssetName;

    /// <summary>
    /// Explicitly saves the currently selected AI Analyst finding to private DKG Working Memory (WM).
    /// Privacy-by-default: never runs automatically and never performs on-chain VM writes.
    /// </summary>
    [RelayCommand]
    private async Task SaveSelectedFindingToDkgWmAsync()
    {
        if (SelectedFinding is null)
        {
            DkgMemoryStatusText = "Select an AI Analyst finding first before saving to Working Memory.";
            return;
        }

        var dkgHome = ResolveLocalDkgHome();
        if (dkgHome is null)
        {
            DkgMemoryStatusText = "Local DKG v10 Edge Node not detected; Working Memory write skipped.";
            return;
        }

        var graphId = string.IsNullOrWhiteSpace(DkgContextGraphId)
            ? "axiom-security-memory"
            : DkgContextGraphId.Trim();
        var assetName = BuildSafeAssetName(SelectedFinding);

        using var client = new DkgMemoryClient(dkgHome);
        await client.EnsureContextGraphAsync(graphId, graphId, "Axiom agent security memory", accessPolicy: 1)
            .ConfigureAwait(false);

        var (indicator, indicatorType) = ExtractFindingIndicator(SelectedFinding);
        var finding = new DkgThreatFinding(
            FindingId: assetName,
            Indicator: indicator,
            IndicatorType: indicatorType,
            Category: "ai-analyst-triage",
            Severity: NormalizeFindingSeverity(SelectedFinding.Severity),
            Summary: SelectedFinding.Summary,
            ObservedUtc: SelectedFinding.AnalysisTimestampUtc,
            SourceComponent: "Axiom.AiAnalyst",
            ActionTaken: "advised",
            RedactedContext: SelectedFinding.RecommendedActions.Count > 0 ? SelectedFinding.RecommendedActions[0] : null);

        var result = await client.WriteFindingToWorkingMemoryAsync(graphId, assetName, finding, finalize: true)
            .ConfigureAwait(false);

        if (result.Success)
        {
            LastDkgAssetName = assetName;
            DkgMemoryStatusText = $"Saved '{assetName}' to Working Memory ({result.QuadCount} quads).";
        }
        else
        {
            DkgMemoryStatusText = $"Working Memory save did not complete: {result.Detail}";
        }
    }

    /// <summary>
    /// Explicitly shares the most recently finalized Working Memory finding into Shared Working Memory (SWM).
    /// </summary>
    [RelayCommand]
    private async Task ShareLastFindingToDkgSwmAsync()
    {
        if (string.IsNullOrWhiteSpace(LastDkgAssetName))
        {
            DkgMemoryStatusText = "Save a finding to Working Memory first before sharing to Shared Working Memory.";
            return;
        }

        var dkgHome = ResolveLocalDkgHome();
        if (dkgHome is null)
        {
            DkgMemoryStatusText = "Local DKG v10 Edge Node not detected; Shared Working Memory share skipped.";
            return;
        }

        var graphId = string.IsNullOrWhiteSpace(DkgContextGraphId)
            ? "axiom-security-memory"
            : DkgContextGraphId.Trim();

        using var client = new DkgMemoryClient(dkgHome);
        var result = await client.ShareFindingToSharedWorkingMemoryAsync(graphId, LastDkgAssetName)
            .ConfigureAwait(false);

        DkgMemoryStatusText = result.Success
            ? $"Shared '{LastDkgAssetName}' to Shared Working Memory (promoted {result.PromotedCount})."
            : $"Shared Working Memory share failed: {result.Detail}";
    }

    private static string? ResolveLocalDkgHome()
    {
        var env = Environment.GetEnvironmentVariable("AXIOM_DKG_HOME") ?? Environment.GetEnvironmentVariable("DKG_HOME");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env.Trim()))
        {
            return env.Trim();
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var resolved = DkgHomeResolver.ResolveEffective(
                localAppData,
                static path => File.Exists(path) ? File.ReadAllText(path) : null,
                Directory.Exists);
            if (Directory.Exists(resolved))
            {
                return resolved;
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var unixHome = string.IsNullOrWhiteSpace(userProfile) ? null : Path.Combine(userProfile, ".dkg");
        return unixHome is not null && Directory.Exists(unixHome) ? unixHome : null;
    }

    private static string BuildSafeAssetName(AiFinding finding) =>
        $"axiom-ai-{finding.AnalysisTimestampUtc.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}";

    private static (string Indicator, string IndicatorType) ExtractFindingIndicator(AiFinding finding)
    {
        var structured = finding.Indicators.FirstOrDefault(static item => !string.IsNullOrWhiteSpace(item.Value));
        if (structured is not null)
        {
            var type = structured.Type.Trim().ToLowerInvariant();
            return (
                structured.Value.Trim(),
                type is "domain" or "ip" or "command" or "package" or "skill" or "process" ? type : "domain");
        }

        return (finding.Summary.Length > 80 ? finding.Summary[..80] : finding.Summary, "process");
    }

    private static string NormalizeFindingSeverity(string severity)
    {
        var lower = severity.Trim().ToLowerInvariant();
        return lower is "low" or "medium" or "high" or "critical" ? lower : "medium";
    }
}
