// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using Axiom.Contracts.Ipc;

namespace Axiom.Service;

/// <summary>
/// Service-owned MCP server identity and tool-definition pin store. Persists approved baselines
/// and pending tool hashes atomically under machine-protected storage so an unprivileged agent
/// cannot self-approve schema drift or server binary replacement.
/// </summary>
public sealed class McpPinStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public McpPinStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    public string StorePath => _path;

    public static string DefaultStorePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Axiom",
        "mcp-pins.json");

    /// <summary>
    /// Verifies an incoming <see cref="McpVerifyPinRequest"/> against the persisted baseline.
    /// Never auto-approves new/changed tools and never overwrites an approved server identity
    /// when a binary/args/cwd mismatch is detected.
    /// </summary>
    public McpVerifyPinResponse Verify(McpVerifyPinRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_gate)
        {
            var document = LoadUnlocked();
            var now = DateTimeOffset.UtcNow;

            if (!document.Servers.TryGetValue(request.ServerId, out var existing))
            {
                var pending = BuildPendingMap(request.Tools, out var duplicateNames);
                var blocked = request.Tools
                    .Select(tool => tool.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();

                document.Revision++;
                document.Servers[request.ServerId] = new StoredServerPin
                {
                    ServerId = request.ServerId,
                    Identity = null,
                    PendingIdentity = ToIdentity(request),
                    ApprovedTools = new Dictionary<string, string>(StringComparer.Ordinal),
                    PendingTools = pending,
                    UpdatedUtc = now,
                };
                SaveUnlocked(document);

                var reason = duplicateNames.Count > 0
                    ? $"Unapproved server '{request.ServerId}' with duplicate tool definitions: {string.Join(", ", duplicateNames)}."
                    : $"MCP server '{request.ServerId}' is not yet approved.";

                return new McpVerifyPinResponse
                {
                    PinRevision = document.Revision,
                    Approved = [],
                    Blocked = blocked,
                    Reason = reason,
                    RequiresApproval = blocked.Length > 0 || existing is null,
                };
            }

            var incomingIdentity = ToIdentity(request);
            if (existing.Identity is not null && !IdentityEquals(existing.Identity, incomingIdentity))
            {
                // Preserve the approved baseline; record the mismatched identity as pending only.
                var pending = BuildPendingMap(request.Tools, out _);
                var blocked = request.Tools
                    .Select(tool => tool.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();

                document.Revision++;
                existing.PendingIdentity = incomingIdentity;
                existing.PendingTools = pending;
                existing.UpdatedUtc = now;
                SaveUnlocked(document);

                return new McpVerifyPinResponse
                {
                    PinRevision = document.Revision,
                    Approved = [],
                    Blocked = blocked,
                    Reason = $"Server identity changed for '{request.ServerId}'; re-approval required.",
                    RequiresApproval = true,
                };
            }

            var pendingTools = BuildPendingMap(request.Tools, out var duplicates);
            var approved = new List<string>();
            var blockedList = new List<string>();
            var dirty = false;

            foreach (var group in request.Tools.GroupBy(tool => tool.Name, StringComparer.Ordinal))
            {
                var name = group.Key;
                if (duplicates.Contains(name))
                {
                    blockedList.Add(name);
                    continue;
                }

                var observedHash = group.First().DefinitionSha256;
                if (existing.Identity is not null &&
                    existing.ApprovedTools.TryGetValue(name, out var expectedHash) &&
                    string.Equals(expectedHash, observedHash, StringComparison.Ordinal))
                {
                    approved.Add(name);
                    if (existing.PendingTools.Remove(name))
                    {
                        dirty = true;
                    }
                }
                else
                {
                    blockedList.Add(name);
                    if (!existing.PendingTools.TryGetValue(name, out var existingPending) ||
                        !string.Equals(existingPending, observedHash, StringComparison.Ordinal))
                    {
                        existing.PendingTools[name] = observedHash;
                        dirty = true;
                    }
                }
            }

            if (dirty)
            {
                document.Revision++;
                existing.UpdatedUtc = now;
                SaveUnlocked(document);
            }

            approved.Sort(StringComparer.Ordinal);
            blockedList.Sort(StringComparer.Ordinal);

            string? summaryReason = null;
            if (duplicates.Count > 0)
            {
                summaryReason = $"Duplicate tool definitions rejected: {string.Join(", ", duplicates.OrderBy(n => n, StringComparer.Ordinal))}.";
            }
            else if (blockedList.Count > 0)
            {
                summaryReason = $"Tools require approval: {string.Join(", ", blockedList)}.";
            }

            return new McpVerifyPinResponse
            {
                PinRevision = document.Revision,
                Approved = approved,
                Blocked = blockedList,
                Reason = summaryReason,
                RequiresApproval = blockedList.Count > 0 || existing.Identity is null,
            };
        }
    }

    /// <summary>
    /// Explicitly approves a server identity and tool set in the service-owned pin store.
    /// </summary>
    public long Approve(McpVerifyPinRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_gate)
        {
            var document = LoadUnlocked();
            var approved = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in request.Tools.GroupBy(tool => tool.Name, StringComparer.Ordinal))
            {
                if (group.Count() > 1)
                {
                    throw new InvalidOperationException($"Duplicate tool name '{group.Key}' cannot be approved.");
                }

                approved[group.Key] = group.First().DefinitionSha256;
            }

            document.Revision++;
            document.Servers[request.ServerId] = new StoredServerPin
            {
                ServerId = request.ServerId,
                Identity = ToIdentity(request),
                PendingIdentity = null,
                ApprovedTools = approved,
                PendingTools = new Dictionary<string, string>(StringComparer.Ordinal),
                UpdatedUtc = DateTimeOffset.UtcNow,
            };
            SaveUnlocked(document);
            return document.Revision;
        }
    }

    private static Dictionary<string, string> BuildPendingMap(
        IReadOnlyList<McpToolPinDto> tools,
        out HashSet<string> duplicates)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        duplicates = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var tool in tools)
        {
            if (!seen.Add(tool.Name))
            {
                duplicates.Add(tool.Name);
                pending.Remove(tool.Name);
                continue;
            }

            pending[tool.Name] = tool.DefinitionSha256;
        }

        return pending;
    }

    private static StoredServerIdentity ToIdentity(McpVerifyPinRequest request) => new()
    {
        ExecutablePath = request.ExecutablePath,
        ExecutableSha256 = request.ExecutableSha256,
        ArgsSha256 = request.ArgsSha256,
        Cwd = request.Cwd,
    };

    private static bool IdentityEquals(StoredServerIdentity left, StoredServerIdentity right) =>
        string.Equals(left.ExecutableSha256, right.ExecutableSha256, StringComparison.Ordinal) &&
        string.Equals(left.ArgsSha256, right.ArgsSha256, StringComparison.Ordinal) &&
        string.Equals(left.Cwd, right.Cwd, StringComparison.OrdinalIgnoreCase);

    private StoredPinDocument LoadUnlocked()
    {
        if (!File.Exists(_path))
        {
            return new StoredPinDocument();
        }

        var json = File.ReadAllText(_path);
        var document = JsonSerializer.Deserialize<StoredPinDocument>(json, IpcJson.Options)
            ?? throw new InvalidDataException("MCP pin store JSON is null or invalid.");

        return document;
    }

    private void SaveUnlocked(StoredPinDocument document)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{_path}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var json = JsonSerializer.Serialize(document, IpcJson.Options);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _path, overwrite: true);
    }

    private sealed class StoredPinDocument
    {
        public long Revision { get; set; }

        public Dictionary<string, StoredServerPin> Servers { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class StoredServerPin
    {
        public string ServerId { get; set; } = string.Empty;

        public StoredServerIdentity? Identity { get; set; }

        public StoredServerIdentity? PendingIdentity { get; set; }

        public Dictionary<string, string> ApprovedTools { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> PendingTools { get; set; } = new(StringComparer.Ordinal);

        public DateTimeOffset UpdatedUtc { get; set; }
    }

    private sealed class StoredServerIdentity
    {
        public string ExecutablePath { get; set; } = string.Empty;

        public string ExecutableSha256 { get; set; } = string.Empty;

        public string ArgsSha256 { get; set; } = string.Empty;

        public string Cwd { get; set; } = string.Empty;
    }
}
