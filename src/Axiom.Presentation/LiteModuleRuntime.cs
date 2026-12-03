// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.IO;
using Axiom.Contracts;
using Axiom.Contracts.Dkg;

namespace Axiom.Presentation;

/// <summary>
/// Discovery and lifecycle helpers for Axiom's lightweight native companions:
/// <c>Axiom.McpGuard</c> (NativeAOT MCP stdio proxy) and <c>membridged</c> (DKG Edge Lite daemon).
/// Neither requires Node.js, Python, Git, or winget.
/// </summary>
public static class LiteModuleRuntime
{
    public const int DefaultMembridgePort = MembridgeClient.DefaultPort;

    public static string McpGuardBinaryName =>
        OperatingSystem.IsWindows() ? "Axiom.McpGuard.exe" : "Axiom.McpGuard";

    public static string MembridgedBinaryName =>
        OperatingSystem.IsWindows() ? "membridged.exe" : "membridged";

    public static string DefaultMembridgeDataDirectory =>
        Path.Combine(AxiomPaths.UserDataDirectory, "membridge");

    public static string? FindMcpGuardExecutable(string? installDir = null) =>
        FindBundledBinary(McpGuardBinaryName, installDir, subDirectory: null);

    public static string? FindMembridgedExecutable(string? installDir = null) =>
        FindBundledBinary(MembridgedBinaryName, installDir, subDirectory: "membridge");

    public static string? TryReadMembridgeToken(string? dataDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(dataDirectory) ? DefaultMembridgeDataDirectory : dataDirectory;
        var tokenPath = Path.Combine(dir, "session.token");
        try
        {
            if (!File.Exists(tokenPath))
            {
                return null;
            }

            var token = File.ReadAllText(tokenPath).Trim();
            return string.IsNullOrWhiteSpace(token) ? null : token;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the bundled <c>membridged</c> daemon in the background if it is installed and not
    /// already listening on <paramref name="port"/>. Returns true when running or started.
    /// </summary>
    public static bool TryEnsureMembridgedStarted(
        string? installDir = null,
        string? dataDirectory = null,
        int port = DefaultMembridgePort,
        string? byoNodeUrl = null,
        string? byoNodeTokenFile = null)
    {
        if (LocalModuleRuntime.IsPortListening(port, timeoutMilliseconds: 250))
        {
            return true;
        }

        var binary = FindMembridgedExecutable(installDir);
        if (string.IsNullOrWhiteSpace(binary))
        {
            return false;
        }

        var dir = string.IsNullOrWhiteSpace(dataDirectory) ? DefaultMembridgeDataDirectory : dataDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            var startInfo = new ProcessStartInfo(binary)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(binary) ?? dir,
            };
            startInfo.ArgumentList.Add("serve");
            startInfo.ArgumentList.Add("--data-dir");
            startInfo.ArgumentList.Add(dir);
            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (!string.IsNullOrWhiteSpace(byoNodeUrl))
            {
                startInfo.ArgumentList.Add("--node-url");
                startInfo.ArgumentList.Add(byoNodeUrl.Trim());
            }

            if (!string.IsNullOrWhiteSpace(byoNodeTokenFile))
            {
                startInfo.ArgumentList.Add("--node-token-file");
                startInfo.ArgumentList.Add(byoNodeTokenFile.Trim());
            }

            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception exception) when (exception is
                     IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? FindBundledBinary(string binaryName, string? installDir, string? subDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(installDir))
        {
            candidates.Add(Path.Combine(installDir, binaryName));
            if (!string.IsNullOrWhiteSpace(subDirectory))
            {
                candidates.Add(Path.Combine(installDir, subDirectory, binaryName));
            }
        }

        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            candidates.Add(Path.Combine(baseDir, binaryName));
            if (!string.IsNullOrWhiteSpace(subDirectory))
            {
                candidates.Add(Path.Combine(baseDir, subDirectory, binaryName));
            }
        }

        var localPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "Axiom");
        candidates.Add(Path.Combine(localPrograms, binaryName));
        if (!string.IsNullOrWhiteSpace(subDirectory))
        {
            candidates.Add(Path.Combine(localPrograms, subDirectory, binaryName));
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}
