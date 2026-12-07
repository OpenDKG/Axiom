// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using Axiom.Service.Hosting.Ipc;

namespace Axiom.Infrastructure.Windows.Ipc;

/// <summary>
/// The caller identity of a client of the Windows named pipe. Write access is granted only to
/// verified Axiom client executables in the same installation directory (so arbitrary same-user
/// processes, including local AI agents, receive read-only access on the pipe).
/// </summary>
public static class WindowsPipeCaller
{
    private const string ReadOnlyPeerReason =
        "Write commands on the Axiom service pipe require the installed Axiom client executable; same-user processes have read-only access.";

    private static readonly HashSet<string> AuthorizedClientFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Axiom.Desktop.exe",
        "Axiom.Desktop.Avalonia.Windows.exe",
        "Axiom.Setup.exe",
        "Axiom-Setup.exe",
        "Axiom.Service.exe",
        "Axiom.McpGuard.exe",
    };

    /// <summary>
    /// Full-access caller for the SID the pipe has already authenticated. <paramref name="sid"/>
    /// becomes the audit-trail actor unchanged.
    /// </summary>
    public static IpcCaller Authenticated(string sid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sid);
        return new IpcCaller(sid, CanWrite: true, WriteDenialReason: null, CanReadPrivate: true, ReadDenialReason: null);
    }

    /// <summary>
    /// Builds the caller capability from the peer's SID, executable image path, and elevation state.
    /// Verified Axiom executables in the service installation directory and elevated Administrator
    /// processes (such as Axiom-Setup.exe running from Downloads or %TEMP%) receive write access;
    /// non-elevated same-user processes (including AI agents) are restricted to read-only commands.
    /// </summary>
    public static IpcCaller ForPeer(
        string sid,
        string? clientImagePath,
        string? serviceDirectory,
        bool isElevatedAdmin = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sid);
        var canWrite = isElevatedAdmin || IsAuthorizedWriteClient(clientImagePath, serviceDirectory);
        return new IpcCaller(
            sid,
            CanWrite: canWrite,
            WriteDenialReason: canWrite ? null : ReadOnlyPeerReason,
            CanReadPrivate: true,
            ReadDenialReason: null);
    }

    internal static bool IsAuthorizedWriteClient(string? clientImagePath, string? serviceDirectory)
    {
        if (string.IsNullOrWhiteSpace(clientImagePath) || string.IsNullOrWhiteSpace(serviceDirectory))
        {
            return false;
        }

        string fullClientPath;
        string fullServiceDir;
        try
        {
            fullClientPath = Path.GetFullPath(clientImagePath);
            fullServiceDir = Path.GetFullPath(serviceDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var fileName = Path.GetFileName(fullClientPath);
        var clientDir = Path.GetDirectoryName(fullClientPath)?
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (AuthorizedClientFileNames.Contains(fileName) &&
            (string.Equals(clientDir, fullServiceDir, StringComparison.OrdinalIgnoreCase) ||
             IsStandardAxiomInstallDirectory(clientDir)))
        {
            return true;
        }

        // Allow in-process test hosts (testhost.exe / dotnet.exe) only when the service itself is
        // running outside protected Program Files / ProgramData installation directories.
        if (!IsProtectedInstallDirectory(fullServiceDir) &&
            (fileName.Equals("testhost.exe", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool IsStandardAxiomInstallDirectory(string? clientDir)
    {
        if (string.IsNullOrWhiteSpace(clientDir))
        {
            return false;
        }

        // Machine-wide Program Files\Axiom (and Service subfolder).
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            var pfAxiom = Path.Combine(programFiles, "Axiom");
            var pfAxiomService = Path.Combine(pfAxiom, "Service");
            if (string.Equals(clientDir, pfAxiom, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(clientDir, pfAxiomService, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Standard per-user install location: <Drive>:\Users\<single-user>\AppData\Local\Programs\Axiom
        // (Axiom.Service.exe runs from C:\Program Files\Axiom\Service while Axiom.Desktop.exe runs here.)
        var normalized = clientDir.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var parts = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 7 &&
               parts[0].Length == 2 &&
               parts[0][1] == ':' &&
               parts[1].Equals("Users", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(parts[2]) &&
               parts[3].Equals("AppData", StringComparison.OrdinalIgnoreCase) &&
               parts[4].Equals("Local", StringComparison.OrdinalIgnoreCase) &&
               parts[5].Equals("Programs", StringComparison.OrdinalIgnoreCase) &&
               parts[6].Equals("Axiom", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProtectedInstallDirectory(string directory)
    {
        foreach (var special in new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData,
        })
        {
            var root = Environment.GetFolderPath(special);
            if (!string.IsNullOrWhiteSpace(root) &&
                directory.StartsWith(
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
