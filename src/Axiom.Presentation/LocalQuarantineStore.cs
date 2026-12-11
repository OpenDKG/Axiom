// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Axiom.Presentation;

public sealed record QuarantinedFileEntry(
    string Id,
    string OriginalPath,
    string FileName,
    string Sha256,
    string Reason,
    DateTimeOffset QuarantinedUtc,
    long SizeBytes)
{
    public string TimeLabel => QuarantinedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string ShortSha256 => Sha256.Length > 14 ? Sha256[..14] + "…" : Sha256;
    public string SizeLabel => SizeBytes >= 1024 * 1024
        ? $"{(SizeBytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture)} MB"
        : $"{Math.Max(1, SizeBytes / 1024)} KB";
}

public sealed record QuarantineResult(bool Success, string Message, QuarantinedFileEntry? Entry = null);

/// <summary>
/// Safe, user-initiated cross-platform file quarantine for Axiom.
/// Never auto-deletes files: moves confirmed suspicious files into a locked quarantine folder
/// with a non-executable <c>.quar</c> extension so the user can always Restore or Delete permanently.
/// Strictly refuses to quarantine OS system directories or Axiom's own install folder.
/// </summary>
public sealed class LocalQuarantineStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly string[] ProtectedPrefixes =
    [
        @"c:\windows\",
        @"c:\program files\axiom\",
        @"c:\programdata\axiom\",
        "/system/",
        "/usr/",
        "/bin/",
        "/sbin/",
        "/lib/",
        "/etc/",
    ];

    private readonly object _gate = new();
    private readonly List<QuarantinedFileEntry> _entries = new();

    public LocalQuarantineStore(string? localAppData = null)
    {
        var baseDir = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local",
                "share");
        }

        QuarantineDirectory = Path.Combine(baseDir, "Axiom", "Quarantine");
        IndexPath = Path.Combine(QuarantineDirectory, "quarantine-index.json");
        LoadExisting();
    }

    public string QuarantineDirectory { get; }

    public string IndexPath { get; }

    public event EventHandler? Updated;

    public IReadOnlyList<QuarantinedFileEntry> GetEntries()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }

    public static bool IsProtectedSystemPath(string path)
    {
        var full = Path.GetFullPath(path).Replace('/', Path.DirectorySeparatorChar);
        var lower = full.ToLowerInvariant();
        if (ProtectedPrefixes.Any(p => lower.StartsWith(p.Replace('/', Path.DirectorySeparatorChar), StringComparison.Ordinal)))
        {
            return true;
        }

        var selfDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();
        return !string.IsNullOrEmpty(selfDir) && lower.StartsWith(selfDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public QuarantineResult QuarantineFile(string filePath, string reason, bool killRunningProcess = true)
    {
        var raw = (filePath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new QuarantineResult(false, "File path is required.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(raw);
        }
        catch (Exception ex)
        {
            return new QuarantineResult(false, $"Invalid file path: {ex.Message}");
        }

        if (IsProtectedSystemPath(fullPath))
        {
            return new QuarantineResult(false, "Refused: cannot quarantine protected OS or Axiom system files.");
        }

        if (!File.Exists(fullPath))
        {
            return new QuarantineResult(false, $"File not found: {fullPath}");
        }

        try
        {
            if (killRunningProcess)
            {
                TryStopMatchingProcesses(fullPath);
            }

            var info = new FileInfo(fullPath);
            var size = info.Length;
            string sha256;
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                sha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
            }

            Directory.CreateDirectory(QuarantineDirectory);
            var id = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..24];
            var quarPath = Path.Combine(QuarantineDirectory, id + ".quar");

            File.Move(fullPath, quarPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(quarPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // Best-effort permission strip on Unix.
                }
            }

            var entry = new QuarantinedFileEntry(
                id,
                fullPath,
                Path.GetFileName(fullPath),
                sha256,
                string.IsNullOrWhiteSpace(reason) ? "User-initiated quarantine" : reason.Trim(),
                DateTimeOffset.UtcNow,
                size);

            lock (_gate)
            {
                _entries.Insert(0, entry);
                SaveIndexLocked();
            }

            Updated?.Invoke(this, EventArgs.Empty);
            return new QuarantineResult(true, $"Quarantined '{entry.FileName}' ({entry.ShortSha256}).", entry);
        }
        catch (Exception ex)
        {
            return new QuarantineResult(false, $"Could not quarantine file: {ex.Message}");
        }
    }

    public QuarantineResult RestoreFile(string id)
    {
        QuarantinedFileEntry? entry;
        lock (_gate)
        {
            entry = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (entry is null)
        {
            return new QuarantineResult(false, "Quarantine entry not found.");
        }

        var quarPath = Path.Combine(QuarantineDirectory, entry.Id + ".quar");
        if (!File.Exists(quarPath))
        {
            RemoveEntry(entry.Id);
            return new QuarantineResult(false, "Quarantined payload file is missing; removed stale index entry.");
        }

        try
        {
            var dest = entry.OriginalPath;
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            if (File.Exists(dest))
            {
                dest += ".restored";
            }

            File.Move(quarPath, dest, overwrite: false);
            RemoveEntry(entry.Id);
            return new QuarantineResult(true, $"Restored '{entry.FileName}' to {dest}.");
        }
        catch (Exception ex)
        {
            return new QuarantineResult(false, $"Restore failed: {ex.Message}");
        }
    }

    public QuarantineResult DeletePermanently(string id)
    {
        QuarantinedFileEntry? entry;
        lock (_gate)
        {
            entry = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (entry is null)
        {
            return new QuarantineResult(false, "Quarantine entry not found.");
        }

        try
        {
            var quarPath = Path.Combine(QuarantineDirectory, entry.Id + ".quar");
            if (File.Exists(quarPath))
            {
                File.Delete(quarPath);
            }

            RemoveEntry(entry.Id);
            return new QuarantineResult(true, $"Permanently deleted '{entry.FileName}'.");
        }
        catch (Exception ex)
        {
            return new QuarantineResult(false, $"Delete failed: {ex.Message}");
        }
    }

    private void RemoveEntry(string id)
    {
        lock (_gate)
        {
            _entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveIndexLocked();
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    private static void TryStopMatchingProcesses(string fullPath)
    {
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var modulePath = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(modulePath) &&
                        string.Equals(Path.GetFullPath(modulePath), fullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Access denied on unrelated/system processes is normal.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Best-effort process stop.
        }
    }

    private void LoadExisting()
    {
        try
        {
            if (!File.Exists(IndexPath))
            {
                return;
            }

            var list = JsonSerializer.Deserialize<List<QuarantinedFileEntry>>(File.ReadAllText(IndexPath), JsonOptions);
            if (list is not null)
            {
                _entries.AddRange(list);
            }
        }
        catch
        {
            // Start clean if index is unreadable.
        }
    }

    private void SaveIndexLocked()
    {
        try
        {
            Directory.CreateDirectory(QuarantineDirectory);
            var json = JsonSerializer.Serialize(_entries, JsonOptions);
            File.WriteAllText(IndexPath, json + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // Never crash UI on index write errors.
        }
    }
}
