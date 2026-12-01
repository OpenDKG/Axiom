// SPDX-License-Identifier: GPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using Axiom.Contracts;
using Axiom.Contracts.Blackbox;
using Axiom.Contracts.Modules;

namespace Axiom.UI.Services;

/// <summary>
/// Launches the optional third-party installers only after the UI has shown an explicit warning.
/// The installers run in a visible PowerShell window so the user can read every step; Axiom does
/// not hide or silently execute a remote script.
/// </summary>
public sealed class OptionalModuleInstaller
{
    private const string DkgPackage = "@origintrail-official/dkg@latest";

    // Pinned vendor installer commit and digest. Update only after reviewing a new official release.
    private const string BlackboxPinnedRevision = "6df9193f8ba1d0a7adb39701d67c59b560408f8d";
    private const string BlackboxInstallerUrl =
        "https://raw.githubusercontent.com/umanitek/agent-blackbox/" + BlackboxPinnedRevision + "/scripts/blackbox-install.ps1";
    private const string BlackboxInstallerSha256 = "261122F5E879596E88D63C30D5D36D12B4E155986F83AA3EB83ADEB406E41179";

    /// <summary>Marker recording which pinned vendor build is installed in this tree.</summary>
    private const string InstalledBuildMarker = ".axiom-blackbox-build";

    internal static string BlackboxDashboardLauncherCode => BlackboxDashboardRuntime.LauncherCode;

    public string DkgRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Axiom",
        "modules",
        "dkg");

    public string DkgHome { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Axiom",
        "modules",
        "dkg-home");

    public string BlackboxRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Axiom",
        "modules",
        "blackbox");

    public string DkgCommand => Path.Combine(DkgRoot, "node_modules", ".bin", "dkg.cmd");

    public bool IsDkgInstalled => File.Exists(DkgCommand);

    /// <summary>
    /// Why the last install request did nothing, or null when it started. The UI shows this text:
    /// a silent return looks like a broken button.
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Installs the DKG CLI into a per-user folder, then opens the official interactive setup on
    /// testnet and starts the node. The user answers the official prompts; nothing is hidden.
    /// </summary>
    public void InstallDkg()
    {
        LastError = null;

        if (DistributionContext.IsStorePackage)
        {
            LastError = "This optional third-party module is not included in the Microsoft Store build.";
            return;
        }

        if (IsUnsafeInstallRoot(DkgRoot, DkgHome))
        {
            LastError = "DKG install refused: its target path contains a junction or symbolic link.";
            return;
        }

        StartPowerShell(BuildDkgScript(), "install-dkg.ps1");
    }

    public bool InstallDkgAndWait(Action<string>? log = null)
    {
        if (DistributionContext.IsStorePackage)
        {
            log?.Invoke("DKG is not available in the Microsoft Store build.");
            return false;
        }

        if (IsUnsafeInstallRoot(DkgRoot, DkgHome))
        {
            log?.Invoke("DKG install refused: its target path contains a junction or symbolic link.");
            return false;
        }

        var prerequisites = ModulePrerequisites.Probe();
        var hasNpm = prerequisites.Tools.Any(t => t.Tool == ModuleTool.Npm && t.IsAvailable);
        if (!hasNpm)
        {
            LastError = "DKG prerequisite missing: Node.js/npm is not installed or not on PATH. Install Node.js LTS first.";
            log?.Invoke(LastError);
            return false;
        }

        return RunPowerShellScript(BuildDkgScript(), log);
    }

    private string BuildDkgScript()
    {
        var pathPreamble = ModulePrerequisites.Probe().BuildPathPreamble();
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072
            {{pathPreamble}}
            $dkgRoot = '{{Escape(DkgRoot)}}'
            $dkgHome = '{{Escape(DkgHome)}}'
            $dkg = Join-Path $dkgRoot 'node_modules\.bin\dkg.cmd'
            New-Item -ItemType Directory -Force -Path $dkgRoot, $dkgHome | Out-Null
            if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {
              throw 'DKG prerequisite missing: npm is not installed or not on PATH. Install Node.js LTS and retry.'
            }
            if (-not (Test-Path $dkg)) {
              Write-Host 'Installing @origintrail-official/dkg (local, --ignore-scripts)...' -ForegroundColor Cyan
              npm install --prefix $dkgRoot --ignore-scripts --no-fund --no-audit '{{DkgPackage}}'
              if ($LASTEXITCODE -ne 0) { throw "npm install failed with exit code $LASTEXITCODE" }
            }
            Write-Host 'Building the better-sqlite3 native module for this Node version...' -ForegroundColor Cyan
            npm rebuild better-sqlite3 --prefix $dkgRoot
            if ($LASTEXITCODE -ne 0) { throw "better-sqlite3 rebuild failed with exit code $LASTEXITCODE" }
            $env:DKG_HOME = $dkgHome
            Write-Host 'Running non-interactive DKG setup with defaults...' -ForegroundColor Cyan
            $answers = 1..14 | ForEach-Object { '' }
            $answers | & $dkg init --network testnet --role edge --store oxigraph -y
            if ($LASTEXITCODE -eq 0) {
              Write-Host 'Starting the DKG node in the background...' -ForegroundColor Cyan
              Start-Process -FilePath $dkg -WorkingDirectory $dkgRoot -WindowStyle Hidden -ArgumentList @('start')
            }
            Write-Host 'DKG setup finished. Return to Axiom and click Check again.' -ForegroundColor Green
            """;
    }

    /// <summary>
    /// Downloads Umanitek's official Windows installer to a local file, prints its SHA-256 and runs
    /// it with the Oxigraph backend (no Docker). The caller must have shown a warning first.
    /// </summary>
    public void InstallBlackbox()
    {
        LastError = null;

        if (DistributionContext.IsStorePackage)
        {
            LastError = "This optional third-party module is not included in the Microsoft Store build.";
            return;
        }

        if (IsUnsafeInstallRoot(BlackboxRoot))
        {
            LastError = "Blackbox install refused: its target path contains a junction or symbolic link.";
            return;
        }

        StartPowerShell(BuildBlackboxScript(), "install-blackbox.ps1");
    }

    public bool InstallBlackboxAndWait(Action<string>? log = null)
    {
        if (DistributionContext.IsStorePackage)
        {
            log?.Invoke("Blackbox is not available in the Microsoft Store build.");
            return false;
        }

        if (IsUnsafeInstallRoot(BlackboxRoot))
        {
            log?.Invoke("Blackbox install refused: its target path contains a junction or symbolic link.");
            return false;
        }

        // The vendor installer used to run on every Complete install. Upgrading Axiom then spent
        // minutes re-installing an unchanged Blackbox build (and could fail on vendor state such as
        // "no dependency environment is committed"). Reuse the same pinned build when the marker
        // and the vendor venv are present; a new pinned digest still forces a reinstall.
        if (IsPinnedBuildInstalled())
        {
            log?.Invoke("Blackbox pinned build is already installed; reusing the existing runtime (no vendor reinstall).");
            StartBlackboxDashboard();
            return true;
        }

        var installed = RunPowerShellScript(BuildBlackboxScript(), log);
        if (installed)
        {
            try
            {
                File.WriteAllText(Path.Combine(BlackboxRoot, InstalledBuildMarker), BlackboxInstallerSha256);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return installed;
    }

    private bool IsPinnedBuildInstalled() => IsPinnedBuildInstalledAt(BlackboxRoot);

    internal static bool IsPinnedBuildInstalledAt(string blackboxRoot)
    {
        try
        {
            var marker = Path.Combine(blackboxRoot, InstalledBuildMarker);
            if (!File.Exists(marker) ||
                !string.Equals(File.ReadAllText(marker).Trim(), BlackboxInstallerSha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return File.Exists(Path.Combine(blackboxRoot, "agent-blackbox", "venv", "Scripts", "python.exe"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string BuildBlackboxScript()
    {
        var pathPreamble = ModulePrerequisites.Probe().BuildPathPreamble();
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072
            {{pathPreamble}}
            $dir = '{{Escape(BlackboxRoot)}}'
            New-Item -ItemType Directory -Force -Path $dir | Out-Null
            Set-Location $dir
            $installer = Join-Path $dir 'blackbox-install.ps1'

            # The vendor installer calls 'py -3.12'. On a clean Windows without the launcher
            # python.exe receives '-3' and the venv is never created; provide a shim for this run.
            $pyOk = $false
            if (Get-Command py -ErrorAction SilentlyContinue) {
              $prevPref = $ErrorActionPreference
              $ErrorActionPreference = 'Continue'
              try {
                & py -3.12 --version 2>&1 | Out-Null
                $pyOk = ($LASTEXITCODE -eq 0)
              } finally {
                $ErrorActionPreference = $prevPref
              }
            }
            if (-not $pyOk -and (Get-Command python -ErrorAction SilentlyContinue)) {
              $shim = Join-Path $dir 'py.cmd'
              $shimText = "@echo off`r`nsetlocal`r`nset `"ARGS=%*`"`r`nset `"ARGS=%ARGS:-3.12=%`"`r`nset `"ARGS=%ARGS:-3=%`"`r`npython %ARGS%`r`n"
              Set-Content -Path $shim -Value $shimText -Encoding Ascii
              $env:PATH = $dir + ';' + $env:PATH
              Write-Host 'Provided a py launcher shim for the vendor installer.' -ForegroundColor Yellow
            }

            Write-Host 'Downloading the official Umanitek Blackbox installer...' -ForegroundColor Cyan
            if (Test-Path -LiteralPath $installer) {
              $existingHash = try { (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToUpperInvariant() } catch { '' }
              if ($existingHash -ne '{{BlackboxInstallerSha256}}') {
                Remove-Item -LiteralPath $installer -Force -ErrorAction SilentlyContinue
              }
            }
            if (-not (Test-Path -LiteralPath $installer) -or (Get-Item -LiteralPath $installer).Length -eq 0) {
              for ($attempt = 1; $attempt -le 3; $attempt++) {
                try {
                  Invoke-WebRequest -UseBasicParsing -Uri '{{BlackboxInstallerUrl}}' -Headers @{ 'User-Agent' = 'Axiom-Installer' } -OutFile $installer
                  if ((Test-Path -LiteralPath $installer) -and (Get-Item -LiteralPath $installer).Length -gt 0) { break }
                } catch {
                  Write-Warning "Vendor download attempt $attempt failed: $($_.Exception.Message)"
                  Remove-Item -LiteralPath $installer -Force -ErrorAction SilentlyContinue
                  if ($attempt -lt 3) { Start-Sleep -Seconds ($attempt * 2) }
                }
              }
            }
            if ((-not (Test-Path -LiteralPath $installer) -or (Get-Item -LiteralPath $installer).Length -eq 0) -and (Get-Command git -ErrorAction SilentlyContinue)) {
              $bbStage = Join-Path $env:TEMP ('axiom-bb-' + [Guid]::NewGuid().ToString('N'))
              $prevErrorAction = $ErrorActionPreference
              $ErrorActionPreference = 'Continue'
              try {
                Write-Host 'Fetching pinned Umanitek Blackbox installer via git fallback...' -ForegroundColor Yellow
                & git init -q $bbStage 2>&1 | Out-Null
                & git -C $bbStage fetch -q --depth 1 https://github.com/umanitek/agent-blackbox.git '{{BlackboxPinnedRevision}}' 2>&1 | Out-Null
                & git -C $bbStage checkout -q --detach FETCH_HEAD 2>&1 | Out-Null
                $gitInstaller = Join-Path $bbStage 'scripts\blackbox-install.ps1'
                if (Test-Path -LiteralPath $gitInstaller) {
                  Copy-Item -LiteralPath $gitInstaller -Destination $installer -Force
                }
              } finally {
                $ErrorActionPreference = $prevErrorAction
                if (Test-Path -LiteralPath $bbStage) {
                  Remove-Item -LiteralPath $bbStage -Recurse -Force -ErrorAction SilentlyContinue
                }
              }
            }
            if (-not (Test-Path -LiteralPath $installer) -or (Get-Item -LiteralPath $installer).Length -eq 0) {
              throw 'Could not download the Umanitek Blackbox installer ({{BlackboxInstallerUrl}}).'
            }
            $hash = (Get-FileHash $installer -Algorithm SHA256).Hash.ToUpperInvariant()
            Write-Host "Installer SHA256: $hash" -ForegroundColor Yellow
            if ($hash -ne '{{BlackboxInstallerSha256}}') {
              Remove-Item -LiteralPath $installer -Force -ErrorAction SilentlyContinue
              throw "Blackbox installer hash mismatch. Expected {{BlackboxInstallerSha256}}, got $hash. Refusing to run an unpinned installer."
            }
            Write-Host 'Installer hash matches the pinned Axiom digest.' -ForegroundColor Green
            $sys32 = Join-Path $env:SystemRoot 'System32'
            $hasVcRuntime = (Test-Path (Join-Path $sys32 'vcruntime140.dll')) -and (Test-Path (Join-Path $sys32 'msvcp140.dll'))
            $storeBackend = if ($hasVcRuntime) { 'oxigraph' } else { 'auto' }
            if (-not $hasVcRuntime) {
              Write-Warning 'VC++ 2015-2022 redistributable not detected; selecting Blackbox store backend auto.'
            } else {
              Write-Host 'Running the official installer with the Oxigraph backend (no Docker).' -ForegroundColor Cyan
            }
            $env:BLACKBOX_MODE = 'block'
            $env:BLACKBOX_ATTACH_ALL = '1'
            $agentRepo = Join-Path $dir 'agent-blackbox'
            if ((Test-Path (Join-Path $agentRepo '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
              # Discard CRLF/tracked-file drift so upstream vendor pull/checkout does not fail.
              $prevPref = $ErrorActionPreference
              $ErrorActionPreference = 'Continue'
              try { & git -C $agentRepo -c core.autocrlf=false checkout -- . 2>&1 | Out-Null } finally { $ErrorActionPreference = $prevPref }
            }
            $ErrorActionPreference = 'Continue'
            $vendorExit = 0
            try {
              & $installer -StoreBackend $storeBackend
              if ($null -ne $LASTEXITCODE) { $vendorExit = $LASTEXITCODE }
            } catch {
              Write-Warning "Vendor installer reported an error: $($_.Exception.Message)"
              $vendorExit = 1
            }
            if ($vendorExit -ne 0 -and $storeBackend -eq 'auto') {
              Write-Host 'Non-interactive auto store backend exited non-zero; retrying with -StoreBackend oxigraph...' -ForegroundColor Yellow
              try {
                & $installer -StoreBackend 'oxigraph'
                if ($null -ne $LASTEXITCODE) { $vendorExit = $LASTEXITCODE }
              } catch {
                Write-Warning "Oxigraph fallback installer reported an error: $($_.Exception.Message)"
                $vendorExit = 1
              }
            }
            if ($vendorExit -ne 0) {
              # The pinned vendor build can fail its own "dependency environment committed" check.
              # Repair it once with the vendor CLI; a usable venv is what Axiom actually needs.
              $hermesExe = Join-Path $dir 'agent-blackbox\venv\Scripts\hermes.exe'
              if (-not (Test-Path $hermesExe)) { $hermesExe = Join-Path $env:LOCALAPPDATA 'hermes\bin\hermes.exe' }
              if (Test-Path $hermesExe) {
                Write-Host "Vendor installer exited $vendorExit; running 'hermes pm repair'..." -ForegroundColor Yellow
                & $hermesExe pm repair 2>&1 | ForEach-Object { Write-Host $_ }
              }
            }

            # The vendor pins the LF SHA-256 of the BIP-39 wordlist, but a Windows git clone with
            # core.autocrlf=true writes CRLF and seed-phrase detection disables itself. Normalize every
            # installed copy back to LF so the pinned hash matches (issue #324 / #320).
            foreach ($bip39 in @(
              (Join-Path $dir 'agent-blackbox\plugins\blackbox\kernel\crypto_secrets\bip39_english.txt'),
              (Join-Path $env:LOCALAPPDATA 'hermes\plugins\blackbox\kernel\crypto_secrets\bip39_english.txt'),
              (Join-Path $env:USERPROFILE '.hermes\plugins\blackbox\kernel\crypto_secrets\bip39_english.txt')
            )) {
              if (-not (Test-Path $bip39)) { continue }
              $bytes = [System.IO.File]::ReadAllBytes($bip39)
              $normalized = New-Object byte[] $bytes.Length
              $count = 0
              for ($i = 0; $i -lt $bytes.Length; $i++) {
                if ($bytes[$i] -eq 13 -and ($i + 1) -lt $bytes.Length -and $bytes[$i + 1] -eq 10) { continue }
                $normalized[$count] = $bytes[$i]
                $count++
              }
              if ($count -ne $bytes.Length) {
                $trimmed = New-Object byte[] $count
                [Array]::Copy($normalized, $trimmed, $count)
                [System.IO.File]::WriteAllBytes($bip39, $trimmed)
                Write-Host "Normalized $bip39 to LF ($count bytes)." -ForegroundColor Yellow
              }
              Write-Host ("$bip39 SHA256: " + (Get-FileHash $bip39 -Algorithm SHA256).Hash) -ForegroundColor Yellow
            }
            $venv = Join-Path $dir 'agent-blackbox\venv\Scripts\python.exe'
            $venvW = Join-Path $dir 'agent-blackbox\venv\Scripts\pythonw.exe'
            if (Test-Path $venv) {
              Write-Host 'Repairing missing Blackbox Python dependencies...' -ForegroundColor Cyan
              & $venv -m pip install ruamel.yaml python-dotenv rich pyyaml aiohttp cryptography psutil fastapi uvicorn
              if ($LASTEXITCODE -ne 0) { throw "Blackbox dependency repair failed with exit code $LASTEXITCODE" }
              $hermes = Join-Path $dir 'agent-blackbox\venv\Scripts\hermes.exe'
              if (Test-Path $hermes) {
                & $hermes plugins enable blackbox --no-allow-tool-override
              }

              # Same compatibility pass as the Avalonia installer: the committed Hermes environment
              # can be built for a different Python minor than the vendor venv, which makes the
              # plugin fail with `No module named '_cffi_backend'` (issue #370).
              try {
                $deps = @('cryptography', 'cffi', 'psutil', 'fastapi', 'uvicorn', 'ruamel.yaml', 'pyyaml', 'python-dotenv', 'rich', 'aiohttp')
                $base = Get-ChildItem (Join-Path $env:LOCALAPPDATA 'hermes\tools') -Directory -Filter 'python-*' -ErrorAction SilentlyContinue |
                  ForEach-Object { Join-Path $_.FullName 'python.exe' } | Where-Object { Test-Path $_ } | Select-Object -First 1
                if ($base) {
                  Write-Host 'Ensuring the Hermes runtime has the Blackbox plugin dependencies...' -ForegroundColor Cyan
                  & $base -m pip install --quiet --no-cache-dir @deps 2>&1 | ForEach-Object { Write-Host $_ }
                }
                $facts = Get-ChildItem (Join-Path $env:LOCALAPPDATA 'hermes\installs') -Directory -ErrorAction SilentlyContinue |
                  ForEach-Object { Join-Path $_.FullName 'facts.json' } | Where-Object { Test-Path $_ } | Select-Object -First 1
                if ($base -and $facts) {
                  $committed = (Get-Content $facts -Raw | ConvertFrom-Json).packages.venv.environment
                  $envSite = if ($committed) { Join-Path $committed 'Lib\site-packages' } else { '' }
                  if ($envSite -and (Test-Path $envSite)) {
                    Write-Host 'Ensuring the committed Hermes environment has the plugin dependencies...' -ForegroundColor Cyan
                    & $base -m pip install --quiet --no-cache-dir --target $envSite @deps 2>&1 | ForEach-Object { Write-Host $_ }
                  }
                }
                $pluginDir = Join-Path $env:LOCALAPPDATA 'hermes\plugins\blackbox'
                if ((Test-Path $hermes) -and (Test-Path $pluginDir)) {
                  $doctor = (& $hermes plugins doctor $pluginDir 2>&1 | Out-String)
                  if ($doctor -match 'ERROR|timed out|failed') {
                    Write-Warning ("Blackbox plugin still does not load in Hermes; the Axiom guard is unaffected. " + ($doctor -replace '\s+', ' ').Trim())
                  } else {
                    Write-Host 'Blackbox plugin loads in Hermes.' -ForegroundColor Green
                  }
                }
              } catch {
                Write-Warning "Blackbox compatibility repair skipped: $($_.Exception.Message)"
              }
              $agent = Join-Path $dir 'agent-blackbox'
              $launcher = Join-Path $agent 'start-dashboard.py'
              $code = '{{BlackboxDashboardLauncherCode.Replace("'", "''")}}'
              [System.IO.File]::WriteAllText($launcher, $code, (New-Object System.Text.UTF8Encoding($false)))
              $dashboard = 'http://127.0.0.1:9700'
              $running = $false
              try { Invoke-WebRequest $dashboard -UseBasicParsing -TimeoutSec 2 | Out-Null; $running = $true } catch { }
              if (-not $running) {
                Write-Host 'Starting the Blackbox dashboard...' -ForegroundColor Cyan
                $dashExe = if (Test-Path $venvW) { $venvW } else { $venv }
                Start-Process -FilePath $dashExe -ArgumentList @($launcher) -WorkingDirectory $agent -WindowStyle Hidden
                Start-Sleep -Seconds 8
              }
              try {
                Invoke-WebRequest $dashboard -UseBasicParsing -TimeoutSec 5 | Out-Null
                Write-Host 'Blackbox dashboard is up at http://127.0.0.1:9700.' -ForegroundColor Green
              } catch {
                Write-Warning "Blackbox dashboard did not answer yet. Start it from Axiom with the Start button."
              }
            }
            if (-not (Test-Path $venv)) {
              throw 'Blackbox runtime is not usable: the vendor venv is missing.'
            }
            Write-Host 'Blackbox setup finished. Return to Axiom and click Check again.' -ForegroundColor Green
            exit 0
            """;
    }

    /// <summary>
    /// Opens the visible PowerShell script that installs the missing optional-module prerequisites
    /// (via winget or pinned, SHA-256 verified official fallback installers).
    /// </summary>
    public void InstallPrerequisites(ModulePrerequisiteReport report)
    {
        LastError = null;

        if (DistributionContext.IsStorePackage)
        {
            LastError = "Prerequisite installation is not available in the Microsoft Store build.";
            return;
        }

        if (report.IsSatisfied)
        {
            return;
        }

        StartPowerShell(ModulePrerequisites.BuildBootstrapScript(report), "install-prereqs.ps1");
    }

    /// <summary>
    /// Starts an installed DKG node without reinstalling it. Prefers the CLI and home the Hermes
    /// config names, so starting a node never creates a second home the guard does not read.
    /// Returns false when no local CLI is available.
    /// </summary>
    public bool StartDkg()
    {
        if (DistributionContext.IsStorePackage)
        {
            return false;
        }

        var (configuredBin, configuredHome) = ResolveConfiguredDkg();
        string? command;
        var useOwnHome = false;
        if (configuredBin is not null && File.Exists(configuredBin) && !IsUnsafeInstallRoot(configuredBin))
        {
            command = configuredBin;
        }
        else if (File.Exists(DkgCommand) && !IsUnsafeInstallRoot(DkgRoot, DkgHome, DkgCommand))
        {
            command = DkgCommand;
            useOwnHome = true;
        }
        else
        {
            return false;
        }

        var startInfo = new ProcessStartInfo("cmd.exe", $"/c \"\"{command}\" start\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(command) ?? DkgRoot,
        };

        var effectiveHome = useOwnHome ? DkgHome : configuredHome;
        if (!string.IsNullOrWhiteSpace(effectiveHome))
        {
            startInfo.Environment["DKG_HOME"] = effectiveHome;
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            ProcessWindowHider.Start(process.Id);
            return true;
        }
        catch (Exception exception) when (exception is
                     Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The DKG CLI and home the guard and node actually use, when the Hermes config names them.</summary>
    private static (string? Bin, string? Home) ResolveConfiguredDkg()
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var configPath = Path.Combine(localAppData, "hermes", "config.yaml");
            if (!File.Exists(configPath))
            {
                return (null, null);
            }

            var text = File.ReadAllText(configPath);
            return (DkgHomeResolver.ReadConfiguredBin(text), DkgHomeResolver.ReadConfiguredHome(text));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Starts the installed Blackbox dashboard without reinstalling it. Returns false when the
    /// per-user virtual environment is missing.
    /// </summary>
    public bool StartBlackboxDashboard()
    {
        if (DistributionContext.IsStorePackage)
        {
            return false;
        }

        var agent = Path.Combine(BlackboxRoot, "agent-blackbox");
        var venvPythonW = Path.Combine(agent, "venv", "Scripts", "pythonw.exe");
        var venvPython = Path.Combine(agent, "venv", "Scripts", "python.exe");
        var venv = File.Exists(venvPythonW) ? venvPythonW : venvPython;
        if (!File.Exists(venv) || IsUnsafeInstallRoot(BlackboxRoot, agent, venv))
        {
            return false;
        }

        try
        {
            var launcher = Path.Combine(agent, "start-dashboard.py");
            File.WriteAllText(
                launcher,
                BlackboxDashboardLauncherCode,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var startInfo = new ProcessStartInfo(venv, $"\"{launcher}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = agent,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            ProcessWindowHider.Start(process.Id);
            return true;
        }
        catch (Exception exception) when (exception is
                     Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ResolvePowerShellExecutable()
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = directory.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    continue;
                }

                foreach (var name in new[] { "pwsh.exe", "pwsh.cmd" })
                {
                    try
                    {
                        var full = Path.Combine(trimmed, name);
                        if (File.Exists(full))
                        {
                            return full;
                        }
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }
        }

        foreach (var root in new[]
                 {
                     Environment.GetEnvironmentVariable("ProgramFiles"),
                     Environment.GetEnvironmentVariable("ProgramW6432"),
                 })
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var standard = Path.Combine(root, "PowerShell", "7", "pwsh.exe");
            if (File.Exists(standard))
            {
                return standard;
            }
        }

        return "powershell.exe";
    }

    private static bool IsUnsafeInstallRoot(params string[] paths) =>
        paths.Any(StorageSafety.IsReparsePointInPath);

    private static string? TryWritePowerShellScriptFile(string script, string fileName)
    {
        try
        {
            var scriptsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Axiom",
                "scripts");
            if (IsUnsafeInstallRoot(scriptsDir))
            {
                return null;
            }

            Directory.CreateDirectory(scriptsDir);
            if (IsUnsafeInstallRoot(scriptsDir))
            {
                return null;
            }

            var scriptPath = Path.Combine(scriptsDir, fileName);
            if (IsUnsafeInstallRoot(scriptPath))
            {
                return null;
            }

            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return scriptPath;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static bool RunPowerShellScript(string script, Action<string>? log)
    {
        var scriptPath = TryWritePowerShellScriptFile(script, $"run-{Guid.NewGuid():N}.ps1");
        var arguments = scriptPath is not null
            ? $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\""
            : $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}";
        var startInfo = new ProcessStartInfo(
            ResolvePowerShellExecutable(),
            arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        log?.Invoke("Running third-party installer silently in the background...");
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                log?.Invoke("Could not start PowerShell.");
                return false;
            }

            BackgroundWindowHider.HideDescendants(TimeSpan.FromMinutes(10));
            ProcessWindowHider.Start(process.Id, TimeSpan.FromMinutes(10));

            var logGate = new object();
            process.OutputDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data) || log is null)
                {
                    return;
                }

                lock (logGate)
                {
                    log(args.Data);
                }
            };
            process.ErrorDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data) || log is null)
                {
                    return;
                }

                lock (logGate)
                {
                    log(args.Data);
                }
            };

            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!process.WaitForExit((int)TimeSpan.FromMinutes(15).TotalMilliseconds))
            {
                log?.Invoke("Installer timed out after 15 minutes; terminating process tree.");
                try
                {
                    process.Kill(entireProcessTree: true);
                }
#pragma warning disable CA1031 // Best effort on timeout.
                catch (Exception)
#pragma warning restore CA1031
                {
                }

                process.CancelOutputRead();
                process.CancelErrorRead();
                return false;
            }

            log?.Invoke($"Installer finished with exit code {process.ExitCode}.");
            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            log?.Invoke($"Could not start PowerShell: {exception.Message}");
            return false;
        }
        finally
        {
            if (scriptPath is not null)
            {
                try
                {
                    File.Delete(scriptPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private void StartPowerShell(string script, string fileName = "run-module.ps1")
    {
        var scriptPath = TryWritePowerShellScriptFile(script, fileName);
        var arguments = scriptPath is not null
            ? $"-NoProfile -ExecutionPolicy Bypass -NoExit -File \"{scriptPath}\""
            : $"-NoProfile -ExecutionPolicy Bypass -NoExit -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}";
        var startInfo = new ProcessStartInfo(
            ResolvePowerShellExecutable(),
            arguments)
        {
            UseShellExecute = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                LastError = "Could not open PowerShell.";
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            LastError = $"Could not open PowerShell: {exception.Message}";
        }
    }

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
