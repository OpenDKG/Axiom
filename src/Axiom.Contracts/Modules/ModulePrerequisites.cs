// SPDX-License-Identifier: GPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;

namespace Axiom.Contracts.Modules;

/// <summary>
/// External tools the optional modules need before their installers can run. The installers are
/// third-party scripts: DKG is installed with npm, and Blackbox clones its repository with git and
/// builds a Python virtual environment.
/// </summary>
public enum ModuleTool
{
    Node,
    Npm,
    Python,
    Git,
}

/// <summary>One tool and where it was found, if anywhere.</summary>
public sealed record ModuleToolStatus(
    ModuleTool Tool,
    string DisplayName,
    string? Directory,
    string? Executable,
    string? Version = null)
{
    public bool IsAvailable => Directory is not null;
}

/// <summary>
/// Result of looking for the optional-module prerequisites.
/// </summary>
/// <remarks>
/// Discovery deliberately searches the well-known install folders in addition to PATH. The running
/// desktop process keeps the PATH it started with, so a tool the user installed after Axiom started
/// would otherwise stay invisible until the next launch.
/// </remarks>
public sealed class ModulePrerequisiteReport
{
    public ModulePrerequisiteReport(
        IReadOnlyList<ModuleToolStatus> tools,
        IReadOnlyList<string>? rejectedPythonVersions = null,
        string? nodeCompatibilityWarning = null,
        Version? nodeVersion = null)
    {
        Tools = tools;
        RejectedPythonVersions = rejectedPythonVersions ?? [];
        NodeCompatibilityWarning = nodeCompatibilityWarning;
        NodeVersion = nodeVersion;
    }

    public IReadOnlyList<ModuleToolStatus> Tools { get; }

    /// <summary>Python versions that were found but are outside Blackbox's 3.11-3.13 window.</summary>
    public IReadOnlyList<string> RejectedPythonVersions { get; }

    /// <summary>Actionable warning when the detected Node.js runtime is outside the supported LTS window.</summary>
    public string? NodeCompatibilityWarning { get; }

    /// <summary>
    /// The detected Node.js runtime version (for example <c>22.11.0</c>), or null when it could not
    /// be determined. Never throws; reporting the numerical version keeps the warning actionable.
    /// </summary>
    public Version? NodeVersion { get; init; }

    public IReadOnlyList<ModuleToolStatus> Missing =>
        Tools.Where(tool => !tool.IsAvailable).ToArray();

    public bool IsSatisfied => Missing.Count == 0;

    /// <summary>The found tool folders, ready to be prepended to PATH for a child script.</summary>
    public IReadOnlyList<string> SearchDirectories =>
        Tools
            .Where(tool => tool.Directory is not null)
            // Python first: the vendor installer resolves `python` from PATH and must see the
            // compatible interpreter even when an incompatible one comes earlier in the user PATH.
            .OrderBy(tool => tool.Tool == ModuleTool.Python ? 0 : 1)
            .Select(tool => tool.Directory!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public string MissingSummary =>
        string.Join(", ", Missing.Select(tool => tool.DisplayName));

    /// <summary>
    /// A PowerShell snippet that makes the found tools visible to the installer script.
    /// </summary>
    public string BuildPathPreamble()
    {
        var directories = SearchDirectories;
        if (directories.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join(";", directories.Select(Escape));
        return $"$env:PATH = '{joined};' + $env:PATH";
    }

    /// <summary>
    /// A POSIX shell snippet that makes the found tools visible to the installer script.
    /// </summary>
    public string BuildUnixPathPreamble()
    {
        var directories = SearchDirectories;
        if (directories.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join(":", directories.Select(static value => value.Replace("\"", "\\\"", StringComparison.Ordinal)));
        return $"export PATH=\"{joined}:$PATH\"";
    }

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}

/// <summary>
/// Finds the tools the optional Blackbox and DKG installers need, and builds the bootstrap scripts
/// that install missing prerequisites on Windows (winget with SHA-256 verified official fallback
/// installers), Linux (apt), and macOS (Homebrew).
/// </summary>
public static class ModulePrerequisites
{
    private const string VcRedistPackageId = "Microsoft.VCRedist.2015+.x64";

    // Pinned official vendor packages and SHA-256 digests used automatically whenever winget is
    // unavailable or fails (for example on fresh Windows 10/11 or elevated setups).
    public const string VcRedistInstallerUrl =
        "https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9/VC_redist.x64.exe";
    public const string VcRedistInstallerSha256 =
        "9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9";

    public const string NodeZipUrl =
        "https://nodejs.org/dist/v22.23.5/node-v22.23.5-win-x64.zip";
    public const string NodeZipSha256 =
        "4A191082E9706866830379D577D2CC8A50C776FCD9436A8D061B063ED0D9A0E3";
    public const string NodeZipInnerFolder = "node-v22.23.5-win-x64";

    public const string NodeMsiUrl =
        "https://nodejs.org/dist/v22.23.5/node-v22.23.5-x64.msi";
    public const string NodeMsiSha256 =
        "963A110509ECA7E0D6CC009095CCB4117E26D59287876A056B79293AE3FEF238";

    public const string PythonInstallerUrl =
        "https://www.python.org/ftp/python/3.12.10/python-3.12.10-amd64.exe";
    public const string PythonInstallerSha256 =
        "67B5635E80EA51072B87941312D00EC8927C4DB9BA18938F7AD2D27B328B95FB";

    public const string GitInstallerUrl =
        "https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.2/Git-2.56.1.2-64-bit.exe";
    public const string GitInstallerSha256 =
        "4666C08263A3D9E2B2631CC27A4B4B4FAC67CE9815470B8FE10219DC09BD8B1F";

    /// <summary>Blackbox supports Python 3.11 to 3.13; 3.12 is the version Axiom installs.</summary>
    public const int MinPythonMinor = 11;

    public const int MaxPythonMinor = 13;

    public const int PreferredPythonMinor = 12;

    public const string PythonDisplayName = "Python 3.11-3.13";

    private static readonly (ModuleTool Tool, string DisplayName, string[] FileNames)[] WindowsDefinitions =
    [
        (ModuleTool.Node, "Node.js", ["node.exe"]),
        (ModuleTool.Npm, "npm", ["npm.cmd"]),
        (ModuleTool.Python, PythonDisplayName, ["python.exe"]),
        (ModuleTool.Git, "Git", ["git.exe"]),
    ];

    private static readonly (ModuleTool Tool, string DisplayName, string[] FileNames)[] UnixDefinitions =
    [
        (ModuleTool.Node, "Node.js", ["node", "node.exe"]),
        (ModuleTool.Npm, "npm", ["npm", "npm.cmd"]),
        (ModuleTool.Python, PythonDisplayName, ["python3.12", "python3.13", "python3.11", "python3", "python", "python.exe"]),
        (ModuleTool.Git, "Git", ["git", "git.exe"]),
    ];

    private static (ModuleTool Tool, string DisplayName, string[] FileNames)[] Definitions =>
        OperatingSystem.IsWindows() ? WindowsDefinitions : UnixDefinitions;

    /// <summary>Winget package ids used by the bootstrap, in installation order.</summary>
    internal static readonly (ModuleTool Tool, string PackageId, string[] ExtraArguments)[] Bootstrap =
    [
        (ModuleTool.Node, "OpenJS.NodeJS.LTS", []),
        (ModuleTool.Python, "Python.Python.3.12", ["--scope", "user"]),
        (ModuleTool.Git, "Git.Git", []),
    ];

    /// <summary>Probes the current process environment.</summary>
    public static ModulePrerequisiteReport Probe() =>
        Probe(Environment.GetEnvironmentVariable("PATH"), File.Exists, ReadPythonVersion, ReadNodeVersion);

    /// <summary>
    /// Probes the given PATH plus the well-known per-user and per-machine install folders.
    /// <paramref name="fileExists"/> is injectable so the discovery rules stay unit-testable.
    /// <paramref name="readPythonVersion"/> returns "3.12" for a candidate interpreter, or null when
    /// it cannot be run. Python outside 3.11-3.13 is reported as missing so Setup installs 3.12.
    /// </summary>
    public static ModulePrerequisiteReport Probe(
        string? pathValue,
        Func<string, bool> fileExists,
        Func<string, string?>? readPythonVersion = null,
        Func<string, Version?>? readNodeVersion = null)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        var searchDirectories = BuildSearchDirectories(pathValue);
        var readVersion = readPythonVersion ?? (_ => null);
        var rejected = new List<string>();
        string? nodeCompatibilityWarning = null;
        Version? nodeVersion = null;

        var statuses = Definitions.Select(definition =>
        {
            foreach (var directory in searchDirectories)
            {
                foreach (var fileName in definition.FileNames)
                {
                    var candidate = Path.Combine(directory, fileName);
                    if (!fileExists(candidate))
                    {
                        continue;
                    }

                    if (definition.Tool != ModuleTool.Python)
                    {
                        if (definition.Tool == ModuleTool.Node && readNodeVersion is not null)
                        {
                            nodeVersion = readNodeVersion(candidate);
                            nodeCompatibilityWarning = ValidateNodeCompatibility(nodeVersion);
                            return new ModuleToolStatus(
                                definition.Tool,
                                definition.DisplayName,
                                directory,
                                candidate,
                                nodeVersion?.ToString());
                        }

                        return new ModuleToolStatus(definition.Tool, definition.DisplayName, directory, candidate);
                    }

                    var version = readVersion(candidate);
                    if (IsSupportedPython(version))
                    {
                        return new ModuleToolStatus(
                            definition.Tool,
                            definition.DisplayName,
                            directory,
                            candidate,
                            version);
                    }

                    // A 3.10 or 3.15 interpreter is not a usable prerequisite: Blackbox's own
                    // installer refuses it, so keep searching for a compatible one.
                    rejected.Add(version ?? candidate);
                }
            }

            return new ModuleToolStatus(definition.Tool, definition.DisplayName, null, null);
        }).ToArray();

        return new ModulePrerequisiteReport(statuses, rejected, nodeCompatibilityWarning, nodeVersion);
    }

    public static bool IsSupportedPython(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var parts = version.Split('.');
        return parts.Length >= 2 &&
               int.TryParse(parts[0], out var major) &&
               int.TryParse(parts[1], out var minor) &&
               major == 3 &&
               minor is >= MinPythonMinor and <= MaxPythonMinor;
    }

    /// <summary>Runs one candidate interpreter and returns "3.12" (or null when it does not run).</summary>
    public static string? ReadPythonVersion(string executable)
    {
        try
        {
            var startInfo = new ProcessStartInfo(executable, "-c \"import sys; print(f'{sys.version_info.major}.{sys.version_info.minor}')\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(4000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                {
                }

                return null;
            }

            Task.WaitAll([stdoutTask, stderrTask], 500);
            var output = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result.Trim() : string.Empty;
            return process.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch (Exception exception) when (exception is
                     Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Parses the output of <c>node --version</c> (for example <c>v22.11.0</c>).</summary>
    public static Version? ParseNodeVersion(string? versionOutput)
    {
        if (string.IsNullOrWhiteSpace(versionOutput))
        {
            return null;
        }

        var trimmed = versionOutput.Trim();
        if (trimmed.Length > 0 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
        {
            trimmed = trimmed[1..];
        }

        return Version.TryParse(trimmed, out var version) ? version : null;
    }

    /// <summary>
    /// Runs one candidate Node.js executable (<c>node --version</c>) and returns its parsed version.
    /// Returns null when the path is empty, the file is missing, the process fails or times out, or
    /// the output cannot be parsed as <c>v&lt;major&gt;.&lt;minor&gt;.&lt;patch&gt;</c>.
    /// </summary>
    public static Version? ReadNodeVersion(string nodePath)
    {
        if (string.IsNullOrWhiteSpace(nodePath) || !File.Exists(nodePath))
        {
            return null;
        }

        try
        {
            var startInfo = new ProcessStartInfo(nodePath, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(4000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                {
                }

                return null;
            }

            Task.WaitAll([stdoutTask, stderrTask], 500);
            var output = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : null;
            return process.ExitCode == 0 ? ParseNodeVersion(output) : null;
        }
        catch (Exception exception) when (exception is
                     Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>DKG v10.1.2 supports the Node.js LTS majors 20, 22 and 24.</summary>
    public static bool IsNodeLtsVersion(Version? version) =>
        version is not null && version.Major is 20 or 22 or 24;

    /// <summary>
    /// Returns an actionable warning when the detected Node.js runtime is outside DKG's supported
    /// LTS window, or null when it is compatible.
    /// </summary>
    public static string? ValidateNodeCompatibility(Version? version)
    {
        if (version is null || IsNodeLtsVersion(version))
        {
            return null;
        }

        // Any non-LTS major is outside the window DKG v10.1.2 is tested against: the odd releases
        // (21/23/25), the too-new 26+ line, and anything older than 20. DKG's own init script
        // hangs or exits 0 on readline EOF under those runtimes, leaving config.json unwritten.
        return $"Node.js v{version.Major}.x detected; DKG v10.1.2 requires Node.js LTS (20, 22, or 24)";
    }

    /// <summary>
    /// PATH entries followed by the default install folders, skipping the Microsoft Store
    /// application-execution aliases: <c>python.exe</c> there only opens the Store page.
    /// </summary>
    internal static IReadOnlyList<string> BuildSearchDirectories(string? pathValue)
    {
        var directories = new List<string>();

        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            directories.AddRange(pathValue
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Trim().Trim('"'))
                .Where(entry => entry.Length > 0));
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            foreach (var candidate in new[]
                     {
                         Path.Combine(programFiles, "nodejs"),
                         Path.Combine(programFilesX86, "nodejs"),
                         Path.Combine(localAppData, "Programs", "nodejs"),
                         Path.Combine(programFiles, "Git", "cmd"),
                         Path.Combine(localAppData, "Programs", "Git", "cmd"),
                         Path.Combine(localAppData, "Programs", "Python", "Python313"),
                         Path.Combine(localAppData, "Programs", "Python", "Python312"),
                         Path.Combine(localAppData, "Programs", "Python", "Python311"),
                         Path.Combine(localAppData, "Programs", "Python", "Python310"),
                         Path.Combine(programFiles, "Python313"),
                         Path.Combine(programFiles, "Python312"),
                         Path.Combine(programFiles, "Python311"),
                     })
            {
                directories.Add(candidate);
            }

            return directories
                .Where(directory => !IsStoreAliasDirectory(directory))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var candidate in new[]
                 {
                     "/opt/homebrew/bin",
                     "/usr/local/bin",
                     "/usr/bin",
                     "/bin",
                     Path.Combine(home, ".local", "bin"),
                     Path.Combine(home, ".npm-global", "bin"),
                     Path.Combine(home, ".bun", "bin"),
                     Path.Combine(home, "bin"),
                 })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                directories.Add(candidate);
            }
        }

        return directories
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsStoreAliasDirectory(string directory) =>
        directory.Contains(@"\WindowsApps", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the Windows PowerShell script that installs missing prerequisites via winget when
    /// available and automatically falls back to pinned, SHA-256 verified official vendor installers.
    /// </summary>
    public static string BuildBootstrapScript(
        ModulePrerequisiteReport report,
        bool includeVcRedist = false,
        bool interactive = true)
    {
        ArgumentNullException.ThrowIfNull(report);

        var missing = report.Missing.Select(tool => tool.Tool).ToHashSet();
        var steps = new List<string>();

        if (includeVcRedist)
        {
            steps.Add(BuildVcRedistStep());
        }

        foreach (var step in Bootstrap)
        {
            var needed = missing.Contains(step.Tool) ||
                         (step.Tool == ModuleTool.Node && missing.Contains(ModuleTool.Npm));
            if (needed)
            {
                steps.Add(BuildToolStep(step.Tool));
            }
        }

        if (steps.Count == 0)
        {
            var pauseLine = interactive ? "\nRead-Host 'Press Enter to close'" : string.Empty;
            return $"Write-Host 'All prerequisites are already installed.' -ForegroundColor Green{pauseLine}\nexit 0";
        }

        var errorPause = interactive ? "\n  Read-Host 'Press Enter to close'" : string.Empty;
        var successFooter = interactive
            ? "Write-Host 'All prerequisites are installed. Return to Axiom and click Check again.' -ForegroundColor Green\nRead-Host 'Press Enter to close'\nexit 0"
            : "Write-Host 'Prerequisite installation finished.' -ForegroundColor Green\nexit 0";

        return $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072

            $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
            $wgCmd = Get-Command winget -ErrorAction SilentlyContinue
            $wingetExe = if ($wgCmd) { $wgCmd.Source } else {
              $localWinget = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe'
              if (Test-Path -LiteralPath $localWinget) { $localWinget } else { $null }
            }
            if (-not $wingetExe) {
              Write-Host 'winget is not available; installing prerequisites with pinned, SHA-256 verified official installers...' -ForegroundColor Yellow
            }

            $dlRoot = Join-Path $env:TEMP ('axiom-prereqs-' + [Guid]::NewGuid().ToString('N'))

            function Invoke-WingetStep {
              param([string]$Label, [string]$PackageId, [string[]]$ExtraArgs)
              if (-not $wingetExe) { return $false }
              Write-Host "Installing $Label via winget..." -ForegroundColor Cyan
              $prev = $ErrorActionPreference
              $ErrorActionPreference = 'Continue'
              $code = 1
              try {
                & $wingetExe install --id $PackageId --silent --accept-package-agreements --accept-source-agreements --disable-interactivity @ExtraArgs
                if ($null -ne $LASTEXITCODE) { $code = [int]$LASTEXITCODE }
              } catch {
                $code = 1
              } finally {
                $ErrorActionPreference = $prev
              }
              if ($code -eq 0 -or $code -eq -1978335189) { return $true }
              Write-Host "winget exited $code for $Label; falling back to verified official installer..." -ForegroundColor Yellow
              return $false
            }

            function Get-VerifiedDownload {
              param([string]$Label, [string]$Url, [string]$Sha256, [string]$FileName)
              New-Item -ItemType Directory -Force -Path $dlRoot | Out-Null
              $dest = Join-Path $dlRoot $FileName
              Write-Host "Downloading official $Label installer..." -ForegroundColor Cyan
              for ($attempt = 1; $attempt -le 2; $attempt++) {
                try {
                  Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $dest
                  if ((Test-Path -LiteralPath $dest) -and (Get-Item -LiteralPath $dest).Length -gt 0) { break }
                } catch {
                  if ($attempt -eq 2) { throw }
                  Start-Sleep -Seconds 2
                }
              }
              if (-not (Test-Path -LiteralPath $dest) -or (Get-Item -LiteralPath $dest).Length -eq 0) {
                throw "Download failed for $Label ($Url)."
              }
              $actual = (Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToUpperInvariant()
              if ($actual -ne $Sha256) {
                Remove-Item -LiteralPath $dest -Force -ErrorAction SilentlyContinue
                throw "SHA-256 mismatch for $Label (expected $Sha256, got $actual). Refusing to run unverified installer."
              }
              Write-Host "$Label SHA-256 verified ($actual)." -ForegroundColor Green
              return $dest
            }

            function Add-UserPathDir {
              param([string]$Dir)
              if (-not (Test-Path -LiteralPath $Dir)) { return }
              $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
              $entries = @()
              if ($userPath) { $entries = $userPath -split ';' | Where-Object { $_ -and $_.Trim() } }
              $alreadySet = $entries | Where-Object { $_.TrimEnd('\') -ieq $Dir.TrimEnd('\') }
              if (-not $alreadySet) {
                $updated = if ($userPath) { "$userPath;$Dir" } else { $Dir }
                [Environment]::SetEnvironmentVariable('Path', $updated, 'User')
              }
              $procEntries = @($env:PATH -split ';') | Where-Object { $_ }
              if (-not ($procEntries | Where-Object { $_.TrimEnd('\') -ieq $Dir.TrimEnd('\') })) {
                $env:PATH = "$Dir;$env:PATH"
              }
            }

            try {
            {{string.Join("\n\n", steps)}}
            } catch {
              Write-Host ("Prerequisite installation failed: " + $_.Exception.Message) -ForegroundColor Red{{errorPause}}
              exit 2
            } finally {
              if (Test-Path -LiteralPath $dlRoot) {
                Remove-Item -LiteralPath $dlRoot -Recurse -Force -ErrorAction SilentlyContinue
              }
            }

            {{successFooter}}
            """;
    }

    private static string BuildVcRedistStep() => $$"""
          if (-not (Invoke-WingetStep 'Visual C++ 2015-2022 Redistributable' '{{VcRedistPackageId}}' @())) {
            $vcExe = Get-VerifiedDownload 'Visual C++ 2015-2022 Redistributable' '{{VcRedistInstallerUrl}}' '{{VcRedistInstallerSha256}}' 'VC_redist.x64.exe'
            Write-Host 'Installing Visual C++ 2015-2022 Redistributable...' -ForegroundColor Cyan
            if ($isAdmin) {
              $vcProc = Start-Process -FilePath $vcExe -ArgumentList @('/install', '/quiet', '/norestart') -Wait -PassThru
              if ($vcProc.ExitCode -notin @(0, 1638, 3010)) {
                throw "VC++ Redistributable installer failed with exit code $($vcProc.ExitCode)."
              }
            } else {
              try {
                $vcProc = Start-Process -FilePath $vcExe -ArgumentList @('/install', '/quiet', '/norestart') -Verb RunAs -Wait -PassThru
                if ($vcProc.ExitCode -notin @(0, 1638, 3010)) {
                  Write-Warning "VC++ Redistributable exited $($vcProc.ExitCode); continuing with remaining prerequisites."
                }
              } catch {
                Write-Warning "VC++ Redistributable installation skipped or declined Elevation ($($_.Exception.Message)); continuing."
              }
            }
          }
        """;

    private static string BuildToolStep(ModuleTool tool) => tool switch
    {
        ModuleTool.Node => BuildNodeStep(),
        ModuleTool.Python => BuildPythonStep(),
        ModuleTool.Git => BuildGitStep(),
        _ => string.Empty,
    };

    private static string BuildNodeStep() => $$"""
          if (-not (Invoke-WingetStep 'Node.js LTS' 'OpenJS.NodeJS.LTS' @())) {
            if ($isAdmin) {
              $nodeMsi = Get-VerifiedDownload 'Node.js LTS v22.23.5' '{{NodeMsiUrl}}' '{{NodeMsiSha256}}' 'node-v22.23.5-x64.msi'
              Write-Host 'Installing Node.js LTS v22.23.5...' -ForegroundColor Cyan
              $nodeProc = Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/i', $nodeMsi, '/qn', '/norestart') -Wait -PassThru
              if ($nodeProc.ExitCode -notin @(0, 3010, 1638)) {
                throw "Node.js MSI installer failed with exit code $($nodeProc.ExitCode)."
              }
              $nodeDir = Join-Path $env:ProgramFiles 'nodejs'
              if (Test-Path -LiteralPath $nodeDir) { $env:PATH = "$nodeDir;$env:PATH" }
            } else {
              $nodeZip = Get-VerifiedDownload 'Node.js LTS v22.23.5' '{{NodeZipUrl}}' '{{NodeZipSha256}}' 'node-v22.23.5-win-x64.zip'
              $nodeStage = Join-Path $dlRoot 'node-extract'
              $nodeTarget = Join-Path $env:LOCALAPPDATA 'Programs\nodejs'
              Write-Host "Extracting Node.js LTS v22.23.5 to $nodeTarget..." -ForegroundColor Cyan
              Add-Type -AssemblyName System.IO.Compression.FileSystem
              [System.IO.Compression.ZipFile]::ExtractToDirectory($nodeZip, $nodeStage)
              $innerDir = Join-Path $nodeStage '{{NodeZipInnerFolder}}'
              if (-not (Test-Path -LiteralPath (Join-Path $innerDir 'node.exe'))) {
                throw 'Extracted Node.js archive did not contain node.exe.'
              }
              New-Item -ItemType Directory -Force -Path $nodeTarget | Out-Null
              Copy-Item -Path (Join-Path $innerDir '*') -Destination $nodeTarget -Recurse -Force
              if (-not (Test-Path -LiteralPath (Join-Path $nodeTarget 'npm.cmd'))) {
                throw 'Node.js install did not produce npm.cmd.'
              }
              Add-UserPathDir $nodeTarget
            }
          }
        """;

    private static string BuildPythonStep() => $$"""
          if (-not (Invoke-WingetStep 'Python 3.12' 'Python.Python.3.12' @('--scope', 'user'))) {
            $pyExe = Get-VerifiedDownload 'Python 3.12.10' '{{PythonInstallerUrl}}' '{{PythonInstallerSha256}}' 'python-3.12.10-amd64.exe'
            $pyScope = if ($isAdmin) { 'InstallAllUsers=1' } else { 'InstallAllUsers=0' }
            Write-Host 'Installing Python 3.12.10...' -ForegroundColor Cyan
            $pyProc = Start-Process -FilePath $pyExe -ArgumentList @('/quiet', $pyScope, 'PrependPath=1', 'Include_pip=1', 'Include_test=0') -Wait -PassThru
            if ($pyProc.ExitCode -notin @(0, 3010, 1638)) {
              throw "Python 3.12.10 installer failed with exit code $($pyProc.ExitCode)."
            }
            $pyDir = if ($isAdmin) { Join-Path $env:ProgramFiles 'Python312' } else { Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312' }
            if (Test-Path -LiteralPath $pyDir) { $env:PATH = "$pyDir;$env:PATH" }
          }
        """;

    private static string BuildGitStep() => $$"""
          if (-not (Invoke-WingetStep 'Git' 'Git.Git' @())) {
            $gitExe = Get-VerifiedDownload 'Git 2.56.1.2' '{{GitInstallerUrl}}' '{{GitInstallerSha256}}' 'Git-2.56.1.2-64-bit.exe'
            $gitScope = if ($isAdmin) { '/ALLUSERS' } else { '/CURRENTUSER' }
            Write-Host 'Installing Git for Windows...' -ForegroundColor Cyan
            $gitProc = Start-Process -FilePath $gitExe -ArgumentList @('/VERYSILENT', '/NORESTART', '/NOCANCEL', '/SP-', '/CLOSEAPPLICATIONS', '/RESTARTAPPLICATIONS', $gitScope) -Wait -PassThru
            if ($gitProc.ExitCode -notin @(0, 3010)) {
              throw "Git installer failed with exit code $($gitProc.ExitCode)."
            }
            $gitDir = if ($isAdmin) { Join-Path $env:ProgramFiles 'Git\cmd' } else { Join-Path $env:LOCALAPPDATA 'Programs\Git\cmd' }
            if (Test-Path -LiteralPath $gitDir) { $env:PATH = "$gitDir;$env:PATH" }
          }
        """;

    /// <summary>
    /// Builds a shell script that installs missing prerequisites on Linux (apt) or macOS (Homebrew).
    /// </summary>
    public static string BuildUnixBootstrapScript(ModulePrerequisiteReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var missing = report.Missing.Select(tool => tool.Tool).ToHashSet();
        var aptPackages = new List<string>();
        var brewPackages = new List<string>();

        if (missing.Contains(ModuleTool.Git))
        {
            aptPackages.Add("git");
            brewPackages.Add("git");
        }

        if (missing.Contains(ModuleTool.Node) || missing.Contains(ModuleTool.Npm))
        {
            aptPackages.Add("nodejs");
            aptPackages.Add("npm");
            brewPackages.Add("node");
        }

        if (missing.Contains(ModuleTool.Python))
        {
            aptPackages.Add("python3");
            aptPackages.Add("python3-venv");
            aptPackages.Add("python3-pip");
            brewPackages.Add("python@3.12");
        }

        var aptLine = aptPackages.Count == 0 ? "true" : $"sudo apt-get update && sudo apt-get install -y {string.Join(' ', aptPackages)}";
        var brewLine = brewPackages.Count == 0 ? "true" : $"brew install {string.Join(' ', brewPackages)}";
        return $$"""
            #!/usr/bin/env bash
            set -euo pipefail
            if [ "$(uname -s)" = "Darwin" ]; then
              if ! command -v brew >/dev/null 2>&1; then
                echo "Homebrew is required to auto-install prerequisites on macOS: https://brew.sh"
                exit 2
              fi
              {{brewLine}}
            else
              if ! command -v apt-get >/dev/null 2>&1; then
                echo "apt-get not found; install Git, Node.js/npm and Python 3.11-3.13 manually."
                exit 2
              fi
              {{aptLine}}
            fi
            echo "Prerequisite installation finished. Return to Axiom and click Check again."
            """;
    }
}
