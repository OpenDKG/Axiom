// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Axiom.Contracts;
using Axiom.Contracts.Blackbox;
using Axiom.Contracts.Community;
using Axiom.Contracts.Files;
using Axiom.Contracts.Modules;
using Axiom.Contracts.Reputation;
using Axiom.UI.Services;
using Axiom.UI.Views;

namespace Axiom.UI.ViewModels;

/// <summary>One loopback probe sample for the activity strip.</summary>
public sealed record ModuleActivity(DateTimeOffset At, bool DkgConnected, bool BlackboxConnected);

/// <summary>Status of one optional security or intelligence module.</summary>
public sealed record SecurityModule(
    string Name,
    string Status,
    string Detail,
    string Glyph,
    bool IsConnected = false,
    bool CanAct = false,
    string ActionLabel = "Install",
    bool CanUninstall = false,
    bool CanSetMode = false)
{
    public bool IsAgentModule => Name is "Blackbox" or "OriginTrail DKG";

    public bool IsSecurityModule => Name is "Reputation provider" or "Community feed" or "File scanning";
}

public sealed partial class FileScanRow : ObservableObject
{
    public FileScanRow(FileScanEntry entry)
    {
        Path = entry.Path;
        Name = System.IO.Path.GetFileName(entry.Path);
        SizeBytes = entry.SizeBytes;
        Sha256 = entry.Sha256;
        SkippedReason = entry.SkippedReason;
    }

    public string Path { get; }

    public string Name { get; }

    public long SizeBytes { get; }

    public string? Sha256 { get; }

    public string? SkippedReason { get; }

    public bool HasHash => Sha256 is not null;

    public string SizeText => $"{SizeBytes:N0} B";

    public string HashText => Sha256 ?? SkippedReason ?? "—";

    public string StatusText => Sha256 is null ? "SKIPPED" : "HASHED";

    [ObservableProperty]
    private string _verdictText = "Not checked";
}

public sealed record CommunityFeedRow(string Sha256, string Name, string Verdict, string Source);

/// <summary>One Hermes/OpenClaw workspace reported by the local Blackbox dashboard.</summary>
public sealed record ProtectedAgent(string Kind, string Target, string Status, string Detail)
{
    public string KindText => Kind.ToLowerInvariant() switch
    {
        "hermes" => "Hermes",
        "openclaw" => "OpenClaw",
        "opencode" => "OpenCode",
        "openchamber" => "OpenChamber",
        "codex" => "Codex",
        "claude" => "Claude Code",
        "cursor" => "Cursor",
        "copilot" => "GitHub Copilot CLI",
        "gemini" => "Gemini CLI",
        "windsurf" => "Windsurf Cascade",
        "cline" => "Cline",
        "zcode" => "ZCode",
        "deepseek" => "DeepSeek Harness",
        _ => Kind,
    };

    public string TargetText => string.IsNullOrWhiteSpace(Target) ? "No workspace detected" : Target;

    /// <summary>
    /// Human-readable state. A configured hook is "HOOKED" until runtime evidence proves that it
    /// reached the local guard; it then becomes "CONNECTED". Blackbox-attached Hermes/OpenClaw
    /// workspaces keep the stronger "PROTECTED" label.
    /// </summary>
    public string DisplayStatus => Status switch
    {
        "HOOK INSTALLED" => "HOOKED",
        "HOOK LOADED" => "CONNECTED",
        "VERIFIED BLOCKING" => "VERIFIED",
        _ => Status,
    };

    public bool IsProtected => Status == "PROTECTED";

    public bool CanTest => Kind is "opencode" or "openchamber" or "codex" or "claude" or "cursor" or "copilot" or "gemini" or "windsurf" or "cline" or "zcode" or "deepseek";

    public string TestResult { get; init; } = string.Empty;

    public bool ProcessRunning { get; init; }

    public bool TrustRequired { get; init; }
}

/// <summary>
/// Security page. Optional modules are read-only status probes; install buttons launch the official
/// third-party installer only after an explicit warning. Axiom does not stop or control a module.
/// </summary>
public sealed partial class SecurityViewModel : PageViewModel, IDisposable
{
    private readonly OptionalModuleProbe _probe = new();

    private readonly OptionalModuleInstaller _installer = new();

    private readonly OptionalModuleUninstaller _uninstaller = new();

    private readonly BlackboxModeStore _blackboxMode = new();

    private readonly BoundedHistory<ModuleActivity> _activityHistory = new(30);

    private readonly ReputationSettingsStore _reputationStore = new();

    private readonly VirusTotalClient _virusTotal = new();

    private readonly CommunityFeedSettingsStore _communityStore = new();

    private readonly CommunityFeedClient _communityClient = new();

    private readonly HttpClient _blackboxClient = OptionalModuleProbe.CreateLoopbackHttpClient(TimeSpan.FromSeconds(4));

    private readonly OpenCodeProtection _openCodeProtection = new();

    private readonly CodexProtection _codexProtection = new();

    private readonly ClaudeProtection _claudeProtection = new();

    private readonly CursorProtection _cursorProtection = new();

    private readonly CopilotProtection _copilotProtection = new();

    private readonly GeminiProtection _geminiProtection = new();

    private readonly WindsurfProtection _windsurfProtection = new();

    private readonly ClineProtection _clineProtection = new();

    private readonly ZCodeProtection _zCodeProtection = new();

    private readonly DeepSeekProtection _deepSeekProtection = new();

    private readonly AgentHookProbe _agentHookProbe = new();

    private readonly UserStateProtection _userStateProtection = new();

    private readonly AgentEvidenceStore _agentEvidence = new();

    private static readonly TimeSpan EvidenceLifetime = TimeSpan.FromMinutes(5);

    private readonly HashSet<string> _verifiedBlockingAgents = new(StringComparer.OrdinalIgnoreCase);

    private bool IsAuditOnly => string.Equals(BlackboxModeText, "audit", StringComparison.OrdinalIgnoreCase);

    private ReputationSettings _reputationSettings = new(false, string.Empty);

    private CommunityFeedSettings _communitySettings = new(false, string.Empty, string.Empty);

    private bool _communityConnected;

    private readonly DispatcherTimer _activityTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    public SecurityViewModel()
        : base("Security", "Optional intelligence and protection modules", "\uE8D7")
    {
        _reputationSettings = _reputationStore.Load();
        _communitySettings = _communityStore.Load();
        _communityConnected = IsBundledStarterAvailable();
        _blackboxModeText = _blackboxMode.GetMode();
        Modules = [];
        SeedCheckingState();

        if (_communitySettings.Enabled && !string.IsNullOrWhiteSpace(_communitySettings.Url))
        {
            _ = RefreshCommunityAsync();
        }

        _activityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _activityTimer.Tick += (_, _) => _ = RefreshAsync();
        _activityTimer.Start();

        _ = RefreshAsync();
    }

    [ObservableProperty]
    private string _dkgBrandLabel = "OriginTrail DKG · checking";

    [ObservableProperty]
    private string _blackboxBrandLabel = "Umanitek Blackbox · checking";

    public ObservableCollection<SecurityModule> Modules { get; }

    public ObservableCollection<ModuleActivity> Activity { get; } = [];

    public ObservableCollection<FileScanRow> FileScanResults { get; } = [];

    public ObservableCollection<CommunityFeedRow> CommunityEntries { get; } = [];

    public ObservableCollection<ProtectedAgent> ProtectedAgents { get; } = [];

    public bool IsAgentProtectionAvailable => !DistributionContext.IsStorePackage;

    [ObservableProperty]
    private string _fileScanStatus = "No folder scanned.";

    [ObservableProperty]
    private string _communityStatusText = "Not configured.";

    [ObservableProperty]
    private string _agentsStatusText = "Blackbox is not connected; no agent protection status is available.";

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _isFetchingCommunity;

    [ObservableProperty]
    private bool _isCheckingHash;

    private string ReputationStatus => _reputationSettings.Enabled && !string.IsNullOrWhiteSpace(_reputationSettings.ApiKey)
        ? "CONFIGURED"
        : "NOT CONFIGURED";

    private string ReputationDetail => _reputationSettings.Enabled && !string.IsNullOrWhiteSpace(_reputationSettings.ApiKey)
        ? "Hash-only lookups enabled; the API key is stored with Windows DPAPI."
        : "No external reputation lookup is enabled. Unknown is shown as unknown.";

    private bool IsCommunityConfigured =>
        _communitySettings.Enabled && !string.IsNullOrWhiteSpace(_communitySettings.Url);

    private bool IsStarterFeed =>
        string.Equals(_communitySettings.Url, CommunityFeedSettingsStore.StarterFeedUrl, StringComparison.OrdinalIgnoreCase);

    private bool IsBundledStarterAvailable() =>
        IsCommunityConfigured &&
        IsStarterFeed &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "community", "feed.json"));

    private string CommunityStatus => IsCommunityConfigured && _communityConnected
        ? "CONNECTED"
        : IsCommunityConfigured ? "CONFIGURED" : "NOT CONFIGURED";

    private string CommunityDetail => IsCommunityConfigured && _communityConnected
        ? IsStarterFeed
            ? "Bundled starter feed loaded; entries are evidence, not a verdict."
            : "HTTPS feed loaded; entries are evidence, not a verdict."
        : IsCommunityConfigured
            ? IsStarterFeed
                ? "Bundled starter feed configured; waiting for the first refresh."
                : "HTTPS feed configured; entries are evidence, not a verdict."
            : "No community report is fetched, verified or published.";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _lastCheckedText = "Not checked yet";

    [ObservableProperty]
    private string _installStatusText = string.Empty;

    [ObservableProperty]
    private string _blackboxModeText = "audit";

    public string StatusTitle
    {
        get
        {
            var connected = Modules.Count(module => module.IsConnected);
            return connected switch
            {
                0 => "Optional modules are off by design",
                1 => "1 optional module connected",
                _ => $"{connected} optional modules connected",
            };
        }
    }

    public string StatusBadge => Modules.Any(module => module.IsConnected) ? "CONNECTED" : "OFFLINE";

    public string StatusText => DistributionContext.IsStorePackage
        ? "Microsoft Store build: optional third-party modules and agent hooks are not included. Core local security features remain available."
        : Modules.Any(module => module.IsConnected)
            ? "Axiom reads loopback status. Install buttons open the official third-party installer only after confirmation."
            : "The standard build is local and offline. Use Install to open the official third-party installer after confirmation.";

    public string AgentStatusTitle
    {
        get
        {
            if (DistributionContext.IsStorePackage)
            {
                return "Agent protection is not included";
            }

            var connected = Modules.Count(module => module.IsAgentModule && module.IsConnected);
            return connected switch
            {
                0 => "No agents connected",
                1 => "1 agent connected",
                _ => $"{connected} agents connected",
            };
        }
    }

    public string AgentStatusBadge => DistributionContext.IsStorePackage
        ? "NOT INCLUDED"
        : Modules.Any(module => module.IsAgentModule && module.IsConnected)
            ? "CONNECTED"
            : "OFFLINE";

    public string AgentStatusText => DistributionContext.IsStorePackage
        ? "Microsoft Store build: optional DKG/Blackbox modules and agent hooks are excluded."
        : "DKG and Blackbox status, install actions and the workspaces they report. " +
          "OpenCode, OpenChamber, Codex, Claude Code, Cursor, GitHub Copilot CLI, Gemini CLI, Windsurf Cascade, Cline, ZCode, DeepSeek Harness and Hermes are listed below; an installed hook is not proof of runtime blocking.";

    public string AgentHookInstallHint => DistributionContext.IsStorePackage
        ? "Agent hook installation is not available in the Microsoft Store build."
        : "Status refresh is read-only. Axiom provisions Axiom-managed hooks for detected harnesses at startup; " +
          "Install/Repair hooks can force a repair. Partial installation leaves all agent hook files unchanged.";

    public string SecurityStatusTitle
    {
        get
        {
            var configured = Modules.Count(module => module.IsSecurityModule && module.IsConnected);
            return configured switch
            {
                0 => "Security modules are not configured",
                1 => "1 security module configured",
                _ => $"{configured} security modules configured",
            };
        }
    }

    public string SecurityStatusBadge => Modules.Any(module => module.IsSecurityModule && module.IsConnected)
        ? "CONFIGURED"
        : "OFFLINE";

    public string SecurityStatusText => DistributionContext.IsStorePackage
        ? "Reputation, community feed and local file scan. Agent protection is not included in the Microsoft Store build."
        : "Reputation, community feed and local file scan. Agent protection lives on the Agents page.";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _activityTimer.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
        _probe.Dispose();
        _virusTotal.Dispose();
        _communityClient.Dispose();
        _blackboxClient.Dispose();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_disposed || IsBusy)
        {
            return;
        }

        IsBusy = true;
        var token = _lifetime.Token;

        try
        {
            if (DistributionContext.IsStorePackage)
            {
                Rebuild(
                    StoreModule("DKG is not included in the Microsoft Store build."),
                    StoreModule("Blackbox is not included in the Microsoft Store build."));
                ProtectedAgents.Clear();
                AgentsStatusText = AgentStatusText;
                LastCheckedText = $"Checked {DateTimeOffset.Now:HH:mm:ss}";
                Activity.Clear();
                return;
            }

            var dkgTask = _probe.ProbeDkgAsync(token);
            var blackboxTask = _probe.ProbeBlackboxAsync(token);

            await Task.WhenAll(dkgTask, blackboxTask).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            Rebuild(dkgTask.Result, blackboxTask.Result);
            LastCheckedText = $"Checked {DateTimeOffset.Now:HH:mm:ss}";
            await RefreshAgentsAsync(blackboxTask.Result.IsConnected).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            _activityHistory.Add(new ModuleActivity(
                DateTimeOffset.Now,
                dkgTask.Result.IsConnected,
                blackboxTask.Result.IsConnected));

            Activity.Clear();
            foreach (var sample in _activityHistory.Items)
            {
                Activity.Add(sample);
            }
        }
        catch (Exception exception) when (_disposed && exception is OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            IsBusy = false;
            if (!_disposed)
            {
                NotifyStatusProperties();
            }
        }
    }

    /// <summary>
    /// Checks the tools the third-party installers need and offers the one-click winget bootstrap.
    /// Returns false when the caller must stop and wait for the user to finish installing.
    /// </summary>
    private bool EnsureModulePrerequisites()
    {
        var report = ModulePrerequisites.Probe();
        if (report.IsSatisfied)
        {
            return true;
        }

        InstallStatusText = $"Missing prerequisites: {report.MissingSummary}.";

        var answer = MessageBox.Show(
            $"The optional module installers need: {report.MissingSummary}.\n\n" +
            "Install them now? A PowerShell window installs them via winget or SHA-256 verified official installers.",
            "Install prerequisites",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            InstallStatusText = $"Install {report.MissingSummary} manually, then click Check again.";
            return false;
        }

        _installer.InstallPrerequisites(report);
        InstallStatusText = _installer.LastError
            ?? $"Prerequisite installer opened in PowerShell for {report.MissingSummary}. Complete it, then click Check again.";
        return false;
    }

    private void SetModuleActionLabel(string moduleName, string label)
    {
        for (var index = 0; index < Modules.Count; index++)
        {
            if (Modules[index].Name == moduleName)
            {
                Modules[index] = Modules[index] with { ActionLabel = label };
                return;
            }
        }
    }

    private async Task<bool> WaitForModuleStartAsync(string moduleName, int attempts = 12)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            await Task.Delay(2000).ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);

            var module = Modules.FirstOrDefault(item => item.Name == moduleName);
            if (module?.IsConnected == true)
            {
                return true;
            }

            // RefreshAsync rebuilds the module list, so keep the visible action label honest
            // while the external process is still starting.
            SetModuleActionLabel(moduleName, "Starting...");
        }

        SetModuleActionLabel(moduleName, "Start");
        return false;
    }

    [RelayCommand]
    private async Task ActOnModuleAsync(string? module)
    {
        if (string.IsNullOrWhiteSpace(module))
        {
            return;
        }

        if (DistributionContext.IsStorePackage &&
            (module.Equals("Blackbox", StringComparison.Ordinal) ||
             module.StartsWith("OriginTrail", StringComparison.Ordinal)))
        {
            InstallStatusText = "This optional third-party module is not included in the Microsoft Store build.";
            return;
        }

        if (module.Equals("File scanning", StringComparison.Ordinal))
        {
            await ScanFilesAsync().ConfigureAwait(true);
            return;
        }

        if (module.Equals("Reputation provider", StringComparison.Ordinal))
        {
            await SetupReputationAsync().ConfigureAwait(true);
            return;
        }

        if (module.Equals("Community feed", StringComparison.Ordinal))
        {
            await SetupCommunityAsync().ConfigureAwait(true);
            return;
        }

        if (module.Equals("Blackbox", StringComparison.Ordinal))
        {
            if (_uninstaller.IsBlackboxRuntimeInstalled)
            {
                SetModuleActionLabel(module, "Starting...");
                InstallStatusText = "Starting the Blackbox dashboard...";
                var started = _installer.StartBlackboxDashboard();
                if (!started)
                {
                    SetModuleActionLabel(module, "Start");
                    InstallStatusText = "Blackbox venv is missing. Reinstall Blackbox to repair it.";
                    return;
                }

                InstallStatusText = "Waiting for the Blackbox dashboard to answer...";
                if (!await WaitForModuleStartAsync(module).ConfigureAwait(true))
                {
                    InstallStatusText = "Blackbox did not answer after 24 seconds. Check its local log or start it manually.";
                }

                return;
            }

            if (!EnsureModulePrerequisites())
            {
                return;
            }

            var confirmation = MessageBox.Show(
                "This downloads and runs Umanitek's official Windows installer with the Oxigraph " +
                "backend (no Docker).\n\nIt installs Python packages, clones the repository and may " +
                "register a scheduled task. Review the installer; continue only if you trust it.",
                "Install Blackbox",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirmation != MessageBoxResult.Yes)
            {
                return;
            }

            _installer.InstallBlackbox();
            if (_installer.LastError is { } blackboxError)
            {
                SetModuleActionLabel(module, "Install");
                InstallStatusText = blackboxError;
                return;
            }

            InstallStatusText = "Blackbox installer opened in PowerShell. Complete it, then click Check again.";
            return;
        }

        if (module.StartsWith("OriginTrail", StringComparison.Ordinal))
        {
            if (_uninstaller.IsDkgRuntimeInstalled)
            {
                SetModuleActionLabel(module, "Starting...");
                InstallStatusText = "Starting the DKG node...";
                var started = _installer.StartDkg();
                if (!started)
                {
                    SetModuleActionLabel(module, "Start");
                    InstallStatusText = "DKG CLI is missing. Reinstall DKG to repair it.";
                    return;
                }

                InstallStatusText = "Waiting for the DKG node to become ready...";
                if (!await WaitForModuleStartAsync(module, attempts: 45).ConfigureAwait(true))
                {
                    InstallStatusText = "DKG did not answer after 90 seconds. Check its local log or start it manually.";
                }

                return;
            }

            if (!EnsureModulePrerequisites())
            {
                return;
            }

            var confirmation = MessageBox.Show(
                "This installs @origintrail-official/dkg into %LOCALAPPDATA%\\Axiom\\modules, " +
                "opens the official testnet setup and starts the node.\n\nIt needs Node.js/npm. Continue?",
                "Install OriginTrail DKG",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirmation != MessageBoxResult.Yes)
            {
                return;
            }

            _installer.InstallDkg();
            if (_installer.LastError is { } dkgError)
            {
                SetModuleActionLabel(module, "Install");
                InstallStatusText = dkgError;
                return;
            }

            InstallStatusText = "DKG installer opened in PowerShell. Complete the prompts, then click Check again.";
        }
    }

    [RelayCommand]
    private async Task TestAgentAsync(ProtectedAgent? agent)
    {
        if (agent is null || !agent.CanTest)
        {
            return;
        }

        var index = ProtectedAgents.IndexOf(agent);
        if (index < 0)
        {
            return;
        }

        ProtectedAgents[index] = agent with { TestResult = "Testing hook adapter…" };
        var result = await _agentHookProbe.TestAsync(agent.Kind, CancellationToken.None).ConfigureAwait(true);
        index = ProtectedAgents.IndexOf(ProtectedAgents.FirstOrDefault(item =>
            item.Kind == agent.Kind && item.Target == agent.Target) ?? agent);
        if (string.Equals(result.Status, "BLOCKED", StringComparison.OrdinalIgnoreCase))
        {
            _verifiedBlockingAgents.Add(agent.Kind);
        }
        else
        {
            _verifiedBlockingAgents.Remove(agent.Kind);
        }

        if (index >= 0)
        {
            ProtectedAgents[index] = ProtectedAgents[index] with
            {
                TestResult = $"{result.Status}: {result.Detail}",
            };
        }
    }

    [RelayCommand]
    private async Task CheckHashAsync(FileScanRow? row)
    {
        if (row?.Sha256 is null)
        {
            return;
        }

        if (!_reputationSettings.Enabled || string.IsNullOrWhiteSpace(_reputationSettings.ApiKey))
        {
            await SetupReputationAsync().ConfigureAwait(true);
            return;
        }

        IsCheckingHash = true;
        row.VerdictText = "Checking…";

        try
        {
            var report = await _virusTotal
                .LookupHashAsync(row.Sha256, _reputationSettings.ApiKey, CancellationToken.None)
                .ConfigureAwait(true);

            row.VerdictText = report.Summary;
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException)
        {
            row.VerdictText = $"Lookup failed: {exception.Message}";
        }
        finally
        {
            IsCheckingHash = false;
        }
    }

    private async Task SetupReputationAsync()
    {
        var window = new ReputationSetupWindow(_reputationSettings)
        {
            Owner = Application.Current.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return;
        }

        _reputationSettings = window.Settings;
        _reputationStore.Save(_reputationSettings);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task SetupCommunityAsync()
    {
        var window = new CommunitySetupWindow(_communitySettings)
        {
            Owner = Application.Current.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return;
        }

        _communitySettings = window.Settings;
        _communityConnected = false;
        _communityStore.Save(_communitySettings);
        await RefreshCommunityAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private Task RefreshCommunityAsync() => LoadCommunityAsync(updateEntries: true);

    [RelayCommand]
    private Task TestCommunityAsync() => LoadCommunityAsync(updateEntries: false);

    private async Task LoadCommunityAsync(bool updateEntries)
    {
        if (!IsCommunityConfigured)
        {
            _communityConnected = false;
            ReplaceCommunityModule();
            CommunityStatusText = "Not configured.";
            return;
        }

        IsFetchingCommunity = true;
        CommunityStatusText = updateEntries ? "Fetching feed…" : "Testing feed…";

        try
        {
            var result = await _communityClient
                .FetchAsync(_communitySettings.Url, _communitySettings.Token, CancellationToken.None)
                .ConfigureAwait(true);

            if (updateEntries)
            {
                CommunityEntries.Clear();
                foreach (var entry in result.Entries)
                {
                    CommunityEntries.Add(new CommunityFeedRow(
                        entry.Sha256,
                        entry.Name ?? "—",
                        entry.Verdict ?? "—",
                        entry.Source ?? "—"));
                }
            }

            _communityConnected = true;
            ReplaceCommunityModule();
            CommunityStatusText = updateEntries
                ? $"{result.Entries.Count} entries fetched at {result.FetchedUtc:HH:mm:ss}."
                : $"Feed test passed: {result.Entries.Count} entries at {result.FetchedUtc:HH:mm:ss}.";
        }
        catch (Exception exception) when (exception is
            HttpRequestException or InvalidDataException or System.Text.Json.JsonException or
            TaskCanceledException or ArgumentException or FileNotFoundException)
        {
            _communityConnected = false;
            ReplaceCommunityModule();
            CommunityStatusText = updateEntries
                ? $"Feed failed: {exception.Message}"
                : $"Feed test failed: {exception.Message}";
        }
        finally
        {
            IsFetchingCommunity = false;
        }
    }

    [RelayCommand]
    private async Task ScanFilesAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select a folder to hash locally",
            Multiselect = false,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        IsScanning = true;
        FileScanStatus = "Scanning selected folder…";
        FileScanResults.Clear();

        try
        {
            var entries = await FileScanner.ScanAsync(dialog.FolderName).ConfigureAwait(true);
            foreach (var entry in entries)
            {
                FileScanResults.Add(new FileScanRow(entry));
            }

            FileScanStatus = $"{entries.Count} file(s) scanned locally. Hashes are not uploaded.";
        }
#pragma warning disable CA1031 // The UI must show a scan failure instead of crashing.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            FileScanStatus = $"Scan failed: {exception.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private async Task UninstallModuleAsync(string? module)
    {
        if (string.IsNullOrWhiteSpace(module))
        {
            return;
        }

        if (DistributionContext.IsStorePackage &&
            (module.Equals("Blackbox", StringComparison.Ordinal) ||
             module.Equals("OriginTrail DKG", StringComparison.Ordinal)))
        {
            InstallStatusText = "This optional third-party module is not included in the Microsoft Store build.";
            return;
        }

        var message = module switch
        {
            "Blackbox" =>
                "Remove the Blackbox folder, its shortcut, .hermes\\blackbox and the Agent Blackbox DKG scheduled task? Other Hermes data and global packages are kept.",
            "OriginTrail DKG" =>
                "Remove the local DKG package and its testnet home? No global npm package is removed.",
            "Reputation provider" =>
                "Delete the stored VirusTotal API key and disable the provider?",
            "Community feed" =>
                "Delete the stored community feed URL and token?",
            _ => null,
        };

        if (message is null)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            message,
            "Uninstall optional module",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        var protectedBefore = await Task.Run(() => _userStateProtection.Capture()).ConfigureAwait(true);
        var allowedChanges = new List<string>();
        var uninstallSucceeded = true;

        switch (module)
        {
            case "Blackbox":
                allowedChanges.Add(_codexProtection.HooksPath);
                allowedChanges.Add(_claudeProtection.SettingsPath);
                allowedChanges.Add(_cursorProtection.HooksPath);
                allowedChanges.Add(_copilotProtection.HooksPath);
                allowedChanges.Add(_geminiProtection.SettingsPath);
                allowedChanges.Add(_windsurfProtection.HooksPath);
                allowedChanges.Add(_clineProtection.HookPath);
                allowedChanges.Add(_zCodeProtection.ConfigPath);
                allowedChanges.Add(_deepSeekProtection.HooksPath);
                allowedChanges.Add(_deepSeekProtection.PatchPath);
                allowedChanges.Add(_uninstaller.OpenCodePlugin);
                allowedChanges.Add(_uninstaller.OpenCodeV1Plugin);
                allowedChanges.Add(_uninstaller.OpenCodeLegacyPlugin);
                uninstallSucceeded = await Task.Run(
                    () => _uninstaller.UninstallBlackboxAndWait()).ConfigureAwait(true);
                InstallStatusText = uninstallSucceeded
                    ? "Blackbox uninstall finished."
                    : "Blackbox uninstall window finished with an error; check the log.";
                break;
            case "OriginTrail DKG":
                uninstallSucceeded = await Task.Run(
                    () => _uninstaller.UninstallDkgAndWait()).ConfigureAwait(true);
                InstallStatusText = uninstallSucceeded
                    ? "DKG uninstall finished."
                    : "DKG uninstall window finished with an error; check the log.";
                break;
            case "Reputation provider":
                allowedChanges.Add(_uninstaller.ReputationSettingsPath);
                await Task.Run(_uninstaller.RemoveReputationSettings).ConfigureAwait(true);
                _reputationSettings = new ReputationSettings(false, string.Empty);
                InstallStatusText = "VirusTotal key removed.";
                break;
            case "Community feed":
                allowedChanges.Add(_uninstaller.CommunitySettingsPath);
                await Task.Run(_uninstaller.RemoveCommunitySettings).ConfigureAwait(true);
                _communitySettings = new CommunityFeedSettings(false, string.Empty, string.Empty);
                _communityConnected = false;
                CommunityEntries.Clear();
                InstallStatusText = "Community feed settings removed.";
                break;
        }

        var unexpectedChanges = await Task.Run(
            () => _userStateProtection.Verify(protectedBefore, allowedChanges)).ConfigureAwait(true);
        if (unexpectedChanges.Count > 0)
        {
            var restoreFailures = await Task.Run(
                () => _userStateProtection.Restore(protectedBefore, unexpectedChanges)).ConfigureAwait(true);
            InstallStatusText = restoreFailures.Count == 0
                ? $"Uninstall detected {unexpectedChanges.Count} protected user-state change(s) and restored them."
                : $"Uninstall detected {unexpectedChanges.Count} protected user-state change(s); " +
                  $"{restoreFailures.Count} could not be restored. Review agent sessions, projects, credentials and Antigravity history.";
        }

        await Task.Delay(500).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task InstallAgentHooksAsync()
    {
        if (!IsAgentProtectionAvailable)
        {
            InstallStatusText = "Agent hook installation is not available in the Microsoft Store build.";
            return;
        }

        var dialog = new AgentHookInstallWindow();
        if (Application.Current?.MainWindow is { } owner)
        {
            dialog.Owner = owner;
        }

        if (dialog.ShowDialog() != true)
        {
            InstallStatusText = "Agent hook installation cancelled. No agent files were changed.";
            return;
        }

        if (!dialog.CompleteInstallation)
        {
            InstallStatusText = "Partial installation selected. No OpenCode, OpenChamber, Codex, Claude Code, Cursor, Copilot, Gemini, Windsurf, Cline, ZCode or DeepSeek Harness hook files were changed.";
            return;
        }

        var snapshot = await Task.Run(() => _userStateProtection.Capture()).ConfigureAwait(true);
        var openCode = _openCodeProtection.EnsureInstalled();
        var codex = _codexProtection.EnsureInstalled();
        var claude = _claudeProtection.EnsureInstalled();
        var cursor = _cursorProtection.EnsureInstalled();
        var copilot = _copilotProtection.EnsureInstalled();
        var gemini = _geminiProtection.EnsureInstalled();
        var windsurf = _windsurfProtection.EnsureInstalled();
        var cline = _clineProtection.EnsureInstalled();
        var zCode = _zCodeProtection.EnsureInstalled();
        var deepSeek = _deepSeekProtection.EnsureInstalled();

        var allowedHookChanges = new[]
        {
            _openCodeProtection.PluginPath,
            _openCodeProtection.V1PluginPath,
            _openCodeProtection.LegacyPluginPath,
            _openCodeProtection.BridgePath,
            _openCodeProtection.PreRenamePluginDirectory,
            _openCodeProtection.PreRenameV1PluginPath,
            _openCodeProtection.PreRenameSingularPluginPath,
            _openCodeProtection.PreRenameBridgePath,
            _codexProtection.HooksPath,
            _codexProtection.HookScriptPath,
            _claudeProtection.SettingsPath,
            _claudeProtection.HookScriptPath,
            _cursorProtection.HooksPath,
            _cursorProtection.HookScriptPath,
            _copilotProtection.HooksPath,
            _copilotProtection.HookScriptPath,
            _copilotProtection.PreRenameHooksPath,
            _geminiProtection.SettingsPath,
            _geminiProtection.HookScriptPath,
            _windsurfProtection.HooksPath,
            _windsurfProtection.HookScriptPath,
            _clineProtection.HookPath,
            _zCodeProtection.ConfigPath,
            _zCodeProtection.HookScriptPath,
            _deepSeekProtection.HooksPath,
            _deepSeekProtection.PatchPath,
            _deepSeekProtection.HookScriptPath,
        };
        var unexpectedChanges = await Task.Run(
            () => _userStateProtection.Verify(snapshot, allowedHookChanges)).ConfigureAwait(true);
        if (unexpectedChanges.Count > 0)
        {
            var restoreFailures = await Task.Run(
                () => _userStateProtection.Restore(snapshot, unexpectedChanges)).ConfigureAwait(true);
            InstallStatusText = restoreFailures.Count == 0
                ? $"Hook installation aborted: {unexpectedChanges.Count} protected user-state file(s) changed unexpectedly and were restored."
                : $"Hook installation aborted: {unexpectedChanges.Count} protected user-state change(s) detected; " +
                  $"{restoreFailures.Count} could not be restored. Review MCP, model, favorite, session and Antigravity history files.";
            await RefreshAsync().ConfigureAwait(true);
            return;
        }

        InstallStatusText =
            $"Hook install result: OpenCode/OpenChamber {(openCode ? "installed" : "skipped")}, " +
            $"Codex {(codex ? "installed" : "skipped")}, Claude Code {(claude ? "installed" : "skipped")}, " +
            $"Cursor {(cursor ? "installed" : "skipped")}, GitHub Copilot CLI {(copilot ? "installed" : "skipped")}, " +
            $"Gemini CLI {(gemini ? "installed" : "skipped")}, Windsurf Cascade {(windsurf ? "installed" : "skipped")}, " +
            $"Cline {(cline ? "installed" : "skipped")}, ZCode {(zCode ? "installed" : "skipped")}, " +
            $"DeepSeek Harness {(deepSeek ? "installed" : "skipped")}. " +
            "Existing managed hook files are backed up beside the originals. " +
            "MCP server definitions, selected models, favorites, sessions and Antigravity history were not changed.";
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SetBlackboxModeAsync(string? mode)
    {
        if (mode is not ("audit" or "block"))
        {
            return;
        }

        var success = _blackboxMode.SetMode(mode);
        BlackboxModeText = mode;
        InstallStatusText = success
            ? $"Blackbox mode set to {mode}."
            : "Could not update the Blackbox mode. Is the Blackbox venv present?";

        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void Restart()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            return;
        }

        var arguments = Environment.GetCommandLineArgs().Skip(1).Select(QuoteArgument);
        using var process = Process.Start(new ProcessStartInfo(executable, string.Join(' ', arguments))
        {
            UseShellExecute = true,
        });

        Application.Current.Shutdown();
    }

    private static string QuoteArgument(string value) =>
        $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    private static OptionalModuleStatus StoreModule(string detail) => new()
    {
        Status = "NOT INCLUDED",
        Detail = detail,
        IsConnected = false,
    };

    private void SeedCheckingState()
    {
        Modules.Add(new SecurityModule(
            "Reputation provider",
            ReputationStatus,
            ReputationDetail,
            "\uE9D9",
            false,
            true,
            "Setup",
            _reputationSettings.Enabled || !string.IsNullOrWhiteSpace(_reputationSettings.ApiKey)));
        if (!DistributionContext.IsStorePackage)
        {
            Modules.Add(new SecurityModule(
                "Blackbox",
                "CHECKING",
                "Looking for a local Blackbox dashboard on 127.0.0.1:9700.",
                "\uE7BA",
                false,
                !_uninstaller.IsBlackboxRuntimeInstalled,
                "Install",
                _uninstaller.IsBlackboxRuntimeInstalled,
                _blackboxMode.IsAvailable));
            Modules.Add(new SecurityModule(
                "OriginTrail DKG",
                "CHECKING",
                "Looking for a local DKG node on 127.0.0.1:9200.",
                "\uE968",
                false,
                !_uninstaller.IsDkgRuntimeInstalled,
                "Install",
                _uninstaller.IsDkgRuntimeInstalled));
        }

        Modules.Add(CreateCommunityModule());
        Modules.Add(new SecurityModule(
            "File scanning",
            "NOT ENABLED",
            "No file is scanned, uploaded, quarantined or deleted.",
            "\uE8A5",
            false,
            true,
            "Scan"));
    }

    private SecurityModule CreateCommunityModule() => new(
        "Community feed",
        CommunityStatus,
        CommunityDetail,
        "\uE774",
        _communityConnected,
        true,
        "Setup",
        IsCommunityConfigured);

    private async Task RefreshAgentsAsync(bool blackboxConnected)
    {
        ProtectedAgents.Clear();

        if (!IsAgentProtectionAvailable)
        {
            AgentsStatusText = AgentStatusText;
            return;
        }

        var continuity = BlackboxLocalState.EvaluateContinuity();
        var guardAndRulesetAvailable = blackboxConnected ||
                                       (continuity.GuardAvailable && continuity.RulesetAvailable);

        // Status refresh is read-only. Startup provisioning handles Axiom-managed hooks separately.
        AddCodexAgents(guardAndRulesetAvailable);
        AddClaudeAgents(guardAndRulesetAvailable);
        AddCursorAgents(guardAndRulesetAvailable);
        AddCopilotAgents(guardAndRulesetAvailable);
        AddGeminiAgents(guardAndRulesetAvailable);
        AddWindsurfAgents(guardAndRulesetAvailable);
        AddClineAgents(guardAndRulesetAvailable);
        AddZCodeAgents(guardAndRulesetAvailable);
        AddDeepSeekAgents(guardAndRulesetAvailable);
        AddOpenCodeAgents(guardAndRulesetAvailable);

        if (!blackboxConnected)
        {
            if (guardAndRulesetAvailable)
            {
                AgentsStatusText = ProtectedAgents.Count == 0
                    ? $"Blackbox dashboard is offline; {continuity.Summary} No agent workspaces were detected."
                    : $"Blackbox dashboard is offline; local guard and cached ruleset remain active for hooked agents. " +
                      $"{continuity.Summary} Installed hooks alone are not proof of runtime blocking.";
            }
            else
            {
                AgentsStatusText = ProtectedAgents.Count == 0
                    ? $"Blackbox is not connected; no agent protection status is available. {continuity.Summary}"
                    : $"Blackbox local guard or ruleset is unavailable; detected agents are not protected by graph rules. {continuity.Summary}";
            }

            return;
        }

        try
        {
            using var response = await _blackboxClient
                .GetAsync("http://127.0.0.1:9700/api/attach-targets", CancellationToken.None)
                .ConfigureAwait(true);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content
                .ReadAsStreamAsync(CancellationToken.None)
                .ConfigureAwait(true);
            using var document = await JsonDocument
                .ParseAsync(stream, cancellationToken: CancellationToken.None)
                .ConfigureAwait(true);

            if (!document.RootElement.TryGetProperty("targets", out var targets) ||
                targets.ValueKind != JsonValueKind.Array)
            {
                AgentsStatusText = "Blackbox did not return an agent target list.";
                return;
            }

            foreach (var target in targets.EnumerateArray())
            {
                var kind = ReadString(target, "kind") ?? "agent";
                var path = ReadString(target, "target") ?? string.Empty;
                var isProtected = target.TryGetProperty("protected", out var protectedElement) &&
                                  protectedElement.ValueKind == JsonValueKind.True;
                var available = !target.TryGetProperty("available", out var availableElement) ||
                                availableElement.ValueKind != JsonValueKind.False;
                var reason = ReadString(target, "disabled_reason");

                var status = isProtected
                    ? "PROTECTED"
                    : available ? "DETECTED" : "NOT DETECTED";
                var detail = reason ?? (isProtected
                    ? "Workspace attached"
                    : available ? "Workspace detected; not attached" : "Not detected on this machine");

                ProtectedAgents.Add(new ProtectedAgent(kind, path, status, detail));
            }

            var runtimeObserved = ProtectedAgents.Count(agent =>
                agent.Status is "VERIFIED BLOCKING" or "HOOK LOADED" or "AUDIT ONLY");
            AgentsStatusText = ProtectedAgents.Count == 0
                ? "No agent workspace was reported."
                : $"Hook activity observed in {runtimeObserved} of {ProtectedAgents.Count} recognized agent workspaces. " +
                  "Installed hooks alone are not proof of runtime blocking.";
        }
        catch (Exception exception) when (exception is
            HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            AgentsStatusText = $"Could not read Blackbox agent targets: {exception.Message}";
        }
    }

    private void AddOpenCodeAgents(bool blackboxConnected)
    {
        if (!_openCodeProtection.IsOpenCodeDetected)
        {
            return;
        }

        var installed = _openCodeProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("opencode", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !installed
            ? "OpenCode config detected; guard plugin not installed or a user plugin occupies the path."
            : evidence is null
                ? "Guard plugin installed; no hook invocation has been observed yet."
                : evidence.IsFailure
                    ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                    : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "opencode",
            _openCodeProtection.ConfigDirectory,
            status,
            detail));

        if (_openCodeProtection.IsOpenChamberDetected)
        {
            var openChamberStatus = AgentProtectionClassifier.Classify(
                detected: true,
                hookConfigured: installed,
                runtimeObserved: false,
                failureObserved: false,
                blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
            ProtectedAgents.Add(new ProtectedAgent(
                "openchamber",
                _openCodeProtection.OpenChamberPath,
                openChamberStatus,
                "OpenChamber detected, but no OpenChamber-specific runtime evidence exists. " +
                "It shares the OpenCode backend; protection is not verified until a test runs in OpenChamber itself."));
        }
    }

    private void AddCodexAgents(bool blackboxConnected)
    {
        if (!_codexProtection.IsCodexDetected)
        {
            return;
        }

        var installed = _codexProtection.IsInstalled;
        var trust = _codexProtection.TrustState;
        var processRunning = AgentProcessProbe.IsRunning("codex");
        var evidence = _agentEvidence.Latest("codex", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected,
            auditOnly: IsAuditOnly,
            trustRequired: trust.TrustRequired,
            verifiedBlocking: _verifiedBlockingAgents.Contains("codex"));
        var detail = !installed
            ? "Codex config detected; lifecycle hooks are missing or malformed."
            : trust.TrustRequired
                ? "Lifecycle hooks are installed, but Codex has not trusted these exact definitions. Open Codex, run /hooks and trust the Axiom hooks."
                : _verifiedBlockingAgents.Contains("codex")
                    ? "Guard-level canary test blocked the benign read. The real Codex process was not exercised."
                    : evidence is null
                        ? (processRunning
                            ? "Codex is running; the hooks are installed and trusted, but no runtime invocation has been observed yet."
                            : "Hooks are installed and trusted; start Codex to verify runtime loading.")
                        : evidence.IsFailure
                            ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                            : $"Runtime observed: {evidence.EventType} at {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end host blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "codex",
            _codexProtection.HooksPath,
            status,
            detail)
        {
            ProcessRunning = processRunning,
            TrustRequired = trust.TrustRequired,
        });
    }

    private void AddClaudeAgents(bool blackboxConnected)
    {
        if (!_claudeProtection.IsClaudeDetected)
        {
            return;
        }

        var installed = _claudeProtection.IsInstalled;
        var processRunning = AgentProcessProbe.IsRunning("claude");
        var evidence = _agentEvidence.Latest("claude", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly, verifiedBlocking: _verifiedBlockingAgents.Contains("claude"));
        var detail = !installed
            ? "Claude Code config detected; lifecycle hooks are missing or malformed."
            : _verifiedBlockingAgents.Contains("claude")
                ? "Guard-level canary test blocked the benign read. The real Claude Code process was not exercised."
                : evidence is null
                    ? (processRunning
                        ? "Claude Code is running; hooks are installed, but no runtime invocation has been observed yet."
                        : "Hooks are installed; start Claude Code to verify runtime loading.")
                    : evidence.IsFailure
                        ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                        : $"Runtime observed: {evidence.EventType} at {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end host blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "claude",
            _claudeProtection.SettingsPath,
            status,
            detail)
        {
            ProcessRunning = processRunning,
        });
    }

    private void AddCursorAgents(bool blackboxConnected)
    {
        if (!_cursorProtection.IsCursorDetected)
        {
            return;
        }

        var installed = _cursorProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("cursor", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !installed
            ? "Cursor config detected; preToolUse hook is missing or malformed."
            : evidence is null
                ? "Hook configuration detected; runtime not verified. Restart Cursor if it was already running."
                : evidence.IsFailure
                    ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                    : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "cursor",
            _cursorProtection.HooksPath,
            status,
            detail));
    }

    private void AddCopilotAgents(bool blackboxConnected)
    {
        if (!_copilotProtection.IsCopilotDetected)
        {
            return;
        }

        var installed = _copilotProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("copilot", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !installed
            ? "GitHub Copilot CLI config detected; preToolUse hook is missing or malformed."
            : evidence is null
                ? "Hook configuration detected; runtime not verified. Restart Copilot CLI if it was already running."
                : evidence.IsFailure
                    ? $"Hook observed but guard failed ({evidence.ErrorCode}); Copilot preToolUse is fail-closed, so check the hook."
                    : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "copilot",
            _copilotProtection.HooksPath,
            status,
            detail));
    }

    private void AddGeminiAgents(bool blackboxConnected)
    {
        if (!_geminiProtection.IsGeminiDetected)
        {
            return;
        }

        var installed = _geminiProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("gemini", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !installed
            ? "Gemini settings detected; BeforeTool hook is missing or malformed. Antigravity CLI may use a different hook surface."
            : evidence is null
                ? "Gemini hook configuration detected; runtime not verified. Antigravity CLI is not assumed to share this surface."
                : evidence.IsFailure
                    ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                    : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. Antigravity history/MCP files were not modified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "gemini",
            _geminiProtection.SettingsPath,
            status,
            detail));
    }

    private void AddWindsurfAgents(bool blackboxConnected)
    {
        if (!_windsurfProtection.IsWindsurfDetected)
        {
            return;
        }

        var installed = _windsurfProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("windsurf", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !installed
            ? "Windsurf config detected; Cascade pre-hooks are missing or malformed."
            : evidence is null
                ? "Hook configuration detected; runtime not verified. Restart Cascade if it was already running."
                : evidence.IsFailure
                    ? $"Hook observed but guard failed ({evidence.ErrorCode}); Cascade blocks only on exit code 2."
                    : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "windsurf",
            _windsurfProtection.HooksPath,
            status,
            detail));
    }

    private void AddClineAgents(bool blackboxConnected)
    {
        if (!_clineProtection.IsClineDetected)
        {
            return;
        }

        var installed = _clineProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("cline", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !installed
            ? "Cline directory detected; global PreToolUse.py hook is missing or user-authored."
            : evidence is null
                ? "Hook file detected; runtime not verified. Cline must have hooks enabled and may need a restart."
                : evidence.IsFailure
                    ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                    : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "cline",
            _clineProtection.HookPath,
            status,
            detail));
    }

    private void AddZCodeAgents(bool blackboxConnected)
    {
        if (!_zCodeProtection.IsZCodeDetected)
        {
            return;
        }

        var installed = _zCodeProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("zcode", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !installed
            ? "ZCode config detected; the user-scope Axiom hook entries are missing or malformed."
            : evidence is null
                ? "Hook config detected; runtime not verified. ZCode snapshots hooks at session start, so restart it or start a new session."
                : evidence.IsFailure
                    ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                    : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "zcode",
            _zCodeProtection.ConfigPath,
            status,
            detail));
    }

    private void AddDeepSeekAgents(bool blackboxConnected)
    {
        if (!_deepSeekProtection.IsDeepSeekDetected)
        {
            return;
        }

        var configured = _deepSeekProtection.IsConfigured;
        var installed = _deepSeekProtection.IsInstalled;
        var evidence = _agentEvidence.Latest("deepseek", EvidenceLifetime);
        var status = AgentProtectionClassifier.Classify(
            detected: true,
            hookConfigured: installed,
            runtimeObserved: evidence is not null,
            failureObserved: evidence?.IsFailure == true,
            blackboxAvailable: blackboxConnected, auditOnly: IsAuditOnly);
        var detail = !configured
            ? "DeepSeek Harness home detected; the Axiom hook file or bridge mount is missing."
            : !_deepSeekProtection.IsBridgeInstalled
                ? "Axiom hooks are prepared, but DeepSeek's dsh-hooks-claude-code bridge is not installed in a DSH profile."
                : _deepSeekProtection.BridgeVersionMismatch is { } bridgeMismatch
                    ? $"Axiom hooks are prepared, but the hook bridge does not match the DSH runtime ({bridgeMismatch}). Install @deepseek-ai/dsh-hooks-claude-code at the runtime's version."
                    : !_deepSeekProtection.NodeRequirementMet
                        ? $"Hook bridge installed, but Node {_deepSeekProtection.NodeVersion} is below the DSH engine requirement ({_deepSeekProtection.NodeRequirement}); dsh may refuse to start."
                        : evidence is null
                            ? "Hook config and bridge mount detected; runtime not verified. Restart DSH."
                            : evidence.IsFailure
                                ? $"Hook observed but guard failed ({evidence.ErrorCode}); fail-open means protection is degraded."
                                : $"Runtime observed: {evidence.EventType} · {evidence.Tool} · {evidence.Timestamp.ToLocalTime():HH:mm:ss}. End-to-end blocking is not verified.";

        ProtectedAgents.Add(new ProtectedAgent(
            "deepseek",
            _deepSeekProtection.HooksPath,
            status,
            detail));
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private void ReplaceCommunityModule()
    {
        for (var index = 0; index < Modules.Count; index++)
        {
            if (Modules[index].Name == "Community feed")
            {
                Modules[index] = CreateCommunityModule();
                break;
            }
        }

        NotifyStatusProperties();
    }

    private void NotifyStatusProperties()
    {
        OnPropertyChanged(nameof(StatusTitle));
        OnPropertyChanged(nameof(StatusBadge));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(AgentStatusTitle));
        OnPropertyChanged(nameof(AgentStatusBadge));
        OnPropertyChanged(nameof(AgentStatusText));
        OnPropertyChanged(nameof(SecurityStatusTitle));
        OnPropertyChanged(nameof(SecurityStatusBadge));
        OnPropertyChanged(nameof(SecurityStatusText));
    }

    private void Rebuild(OptionalModuleStatus dkg, OptionalModuleStatus blackbox)
    {
        DkgBrandLabel = dkg.IsConnected
            ? "Powered by OriginTrail · DKG connected"
            : "OriginTrail DKG · not connected";
        BlackboxBrandLabel = blackbox.IsConnected
            ? "Blackbox by Umanitek · dashboard connected"
            : "Umanitek Blackbox · not connected";
        Modules.Clear();
        Modules.Add(new SecurityModule(
            "Reputation provider",
            ReputationStatus,
            ReputationDetail,
            "\uE9D9",
            false,
            true,
            "Setup",
            _reputationSettings.Enabled || !string.IsNullOrWhiteSpace(_reputationSettings.ApiKey)));
        if (!DistributionContext.IsStorePackage)
        {
            var blackboxInstalled = _uninstaller.IsBlackboxRuntimeInstalled;
            Modules.Add(new SecurityModule(
                "Blackbox",
                blackbox.Status,
                blackbox.Detail,
                "\uE7BA",
                blackbox.IsConnected,
                !blackboxInstalled || !blackbox.IsConnected,
                blackboxInstalled ? "Start" : "Install",
                blackboxInstalled,
                _blackboxMode.IsAvailable));
            var dkgInstalled = _uninstaller.IsDkgRuntimeInstalled;
            Modules.Add(new SecurityModule(
                "OriginTrail DKG",
                dkg.Status,
                dkg.Detail,
                "\uE968",
                dkg.IsConnected,
                !dkgInstalled || !dkg.IsConnected,
                dkgInstalled ? "Start" : "Install",
                dkgInstalled));
        }

        Modules.Add(CreateCommunityModule());
        Modules.Add(new SecurityModule(
            "File scanning",
            "NOT ENABLED",
            "No file is scanned, uploaded, quarantined or deleted.",
            "\uE8A5",
            false,
            true,
            "Scan"));
    }
}
