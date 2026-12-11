// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace Axiom.Presentation;

/// <summary>
/// Lightweight cross-platform (Windows, macOS, Linux) realtime watcher for the user's
/// Downloads folder. Computes SHA-256 asynchronously for newly downloaded executables,
/// installers, scripts, and archives so Axiom can verify them against ThreatBridge's
/// local Bloom filter before the user launches them.
/// </summary>
public sealed class DownloadsThreatWatcher : IDisposable
{
    private const long MaxFileSizeBytes = 150L * 1024 * 1024; // Skip huge ISOs/installers > 150 MB

    private static readonly HashSet<string> WatchedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".dll", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".scr", ".hta",
        ".dmg", ".pkg", ".appimage", ".deb", ".rpm", ".sh", ".zip", ".7z", ".rar",
    };

    private readonly Func<string, string, Task> _onFileHashed;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileSystemWatcher? _watcher;
    private bool _disposed;

    public DownloadsThreatWatcher(Func<string, string, Task> onFileHashed, string? downloadsPath = null)
    {
        _onFileHashed = onFileHashed ?? throw new ArgumentNullException(nameof(onFileHashed));
        WatchedPath = ResolveDownloadsPath(downloadsPath);
        if (string.IsNullOrWhiteSpace(WatchedPath) || !Directory.Exists(WatchedPath))
        {
            return;
        }

        try
        {
            _watcher = new FileSystemWatcher(WatchedPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                EnableRaisingEvents = true,
            };
            _watcher.Created += OnFileEvent;
            _watcher.Renamed += OnRenamedEvent;
            IsWatching = true;
        }
        catch
        {
            // Fail gracefully on restricted or headless environments.
            IsWatching = false;
        }
    }

    public string? WatchedPath { get; }

    public bool IsWatching { get; }

    public static bool IsWatchedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && WatchedExtensions.Contains(ext);
    }

    public static async Task<string?> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileSizeBytes)
            {
                return null;
            }

            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 65536,
                useAsync: true);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexStringLower(hash);
        }
        catch
        {
            return null;
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => ScheduleInspect(e.FullPath);

    private void OnRenamedEvent(object sender, RenamedEventArgs e) => ScheduleInspect(e.FullPath);

    private void ScheduleInspect(string fullPath)
    {
        if (_disposed || !IsWatchedFile(fullPath))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_recentFiles.TryGetValue(fullPath, out var until) && until > now)
        {
            return;
        }

        _recentFiles[fullPath] = now.AddSeconds(10);
        if (_recentFiles.Count > 512)
        {
            _recentFiles.Clear();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Brief settle delay so browsers finish flushing/renaming the download.
                await Task.Delay(450).ConfigureAwait(false);
                if (_disposed)
                {
                    return;
                }

                var sha256 = await ComputeSha256Async(fullPath).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(sha256) && !_disposed)
                {
                    await _onFileHashed(fullPath, sha256).ConfigureAwait(false);
                }
            }
            catch
            {
                // Never crash background watcher.
            }
        });
    }

    private static string? ResolveDownloadsPath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return overridePath;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, "Downloads");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileEvent;
            _watcher.Renamed -= OnRenamedEvent;
            _watcher.Dispose();
        }
    }
}
