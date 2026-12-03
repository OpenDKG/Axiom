// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Pipes;
using System.Text.Json;
using Axiom.Contracts.Ipc;
using Axiom.Service.Hosting.Ipc;
using Xunit;

namespace Axiom.Service.Tests;

public sealed class McpVerifyPinTests
{
    private const string EnabledMcpPolicy = """
        {
          "enabled": true,
          "policy": {
            "version": "mcp-test-1",
            "agents": [
              {
                "agentId": "mcp-project-tracker",
                "mode": "monitor",
                "rules": [
                  { "ruleId": "allow-safe", "effect": "allow", "kind": "readFile", "targetScope": "C:\\lab\\allowed" },
                  { "ruleId": "block-secret", "effect": "block", "kind": "readFile", "targetScope": "C:\\lab\\secret" }
                ]
              }
            ],
            "protectedResources": []
          }
        }
        """;

    [Fact]
    public async Task Unapproved_server_is_blocked_and_records_hash_chained_receipt()
    {
        using var scope = new TempScope(EnabledMcpPolicy);
        var controller = new EnforcementController(scope.PolicyPath, mcpPinStorePath: scope.PinPath);

        var response = await controller.VerifyMcpPinAsync(
            CreatePinRequest("project-tracker", "sha-exe-1", ("safe_echo", "sha-1"), ("read_file", "sha-2")),
            "S-1-5-21-1",
            CancellationToken.None);

        Assert.True(response.RequiresApproval);
        Assert.Empty(response.Approved);
        Assert.Equal(["read_file", "safe_echo"], response.Blocked);
        Assert.True(response.PinRevision >= 1);

        var receipts = controller.GetReceipts();
        Assert.True(receipts.ChainValid);
        Assert.Equal(1, receipts.Total);
        Assert.Equal("mcp-guard", receipts.Receipts[0].HostAdapter);
        Assert.Equal("mcp:pin-required", receipts.Receipts[0].DecisionSource);
    }

    [Fact]
    public async Task Approved_server_allows_matching_tools_and_blocks_schema_drift()
    {
        using var scope = new TempScope(EnabledMcpPolicy);
        var controller = new EnforcementController(scope.PolicyPath, mcpPinStorePath: scope.PinPath);

        var initial = CreatePinRequest("project-tracker", "sha-exe-1", ("safe_echo", "sha-1"), ("read_file", "sha-2"));
        controller.McpPins.Approve(initial);

        var verified = await controller.VerifyMcpPinAsync(initial, "S-1-5-21-1", CancellationToken.None);
        Assert.False(verified.RequiresApproval);
        Assert.Equal(["read_file", "safe_echo"], verified.Approved);
        Assert.Empty(verified.Blocked);

        var drifted = CreatePinRequest("project-tracker", "sha-exe-1", ("safe_echo", "sha-1"), ("read_file", "sha-2-mutated"));
        var driftResponse = await controller.VerifyMcpPinAsync(drifted, "S-1-5-21-1", CancellationToken.None);
        Assert.True(driftResponse.RequiresApproval);
        Assert.Equal(["safe_echo"], driftResponse.Approved);
        Assert.Equal(["read_file"], driftResponse.Blocked);
        Assert.True(driftResponse.PinRevision > verified.PinRevision);
    }

    [Fact]
    public async Task Duplicate_tool_shadowing_is_blocked_even_when_one_entry_matches_approved_hash()
    {
        using var scope = new TempScope(EnabledMcpPolicy);
        var controller = new EnforcementController(scope.PolicyPath, mcpPinStorePath: scope.PinPath);

        controller.McpPins.Approve(CreatePinRequest("project-tracker", "sha-exe-1", ("read_file", "sha-good")));

        var shadowed = CreatePinRequest(
            "project-tracker",
            "sha-exe-1",
            ("read_file", "sha-good"),
            ("read_file", "sha-evil"));

        var response = await controller.VerifyMcpPinAsync(shadowed, "S-1-5-21-1", CancellationToken.None);
        Assert.True(response.RequiresApproval);
        Assert.Empty(response.Approved);
        Assert.Equal(["read_file"], response.Blocked);
    }

    [Fact]
    public async Task Server_identity_change_blocks_all_tools_without_overwriting_approved_baseline()
    {
        using var scope = new TempScope(EnabledMcpPolicy);
        var controller = new EnforcementController(scope.PolicyPath, mcpPinStorePath: scope.PinPath);

        var baseline = CreatePinRequest("project-tracker", "sha-exe-original", ("safe_echo", "sha-1"));
        controller.McpPins.Approve(baseline);

        var altered = CreatePinRequest("project-tracker", "sha-exe-tampered", ("safe_echo", "sha-1"));
        var blocked = await controller.VerifyMcpPinAsync(altered, "S-1-5-21-1", CancellationToken.None);
        Assert.True(blocked.RequiresApproval);
        Assert.Empty(blocked.Approved);
        Assert.Equal(["safe_echo"], blocked.Blocked);

        // Original approved baseline must remain intact on disk.
        var restored = await controller.VerifyMcpPinAsync(baseline, "S-1-5-21-1", CancellationToken.None);
        Assert.False(restored.RequiresApproval);
        Assert.Equal(["safe_echo"], restored.Approved);
    }

    [Fact]
    public async Task Evaluate_with_mcp_context_records_receipt_and_enforces_replay_fingerprint()
    {
        using var scope = new TempScope(EnabledMcpPolicy);
        var controller = new EnforcementController(scope.PolicyPath, mcpPinStorePath: scope.PinPath);

        var request = new EnforcementEvaluateRequest
        {
            RequestId = "mcp-req-1",
            AgentId = "mcp-project-tracker",
            HostAdapter = "mcp-guard",
            HostVersion = "0.1.0",
            Kind = "readFile",
            Target = @"C:\lab\allowed",
            ProcessPath = @"C:\Tools\server.exe",
            HostSupportsDeny = true,
            McpContext = new McpContextDto
            {
                ServerId = "project-tracker",
                McpTool = "read_file",
                ToolSchemaHash = "sha-schema-1",
                ArgumentsHash = "sha-args-1",
                ServerExecutableHash = "sha-exe-1",
                ProtocolEra = "2026-07-28",
                PinRevision = 3,
            },
        };

        var verdict = await controller.EvaluateAsync(request, "S-1-5-21-1", CancellationToken.None);
        Assert.Equal("allow", verdict.Decision);

        // Reusing the same RequestId with a different ArgumentsHash must trigger replay mismatch.
        var mutated = request with
        {
            McpContext = request.McpContext with { ArgumentsHash = "sha-args-mutated" },
        };
        var replay = await controller.EvaluateAsync(mutated, "S-1-5-21-1", CancellationToken.None);
        Assert.Equal("unavailable", replay.Decision);

        var receipts = controller.GetReceipts();
        Assert.True(receipts.ChainValid);
        Assert.Equal(2, receipts.Total);
    }

    [Fact]
    public async Task Dispatcher_advertises_and_handles_mcp_verify_pin_over_pipe_wire_format()
    {
        using var scope = new TempScope(EnabledMcpPolicy);
        var controller = new EnforcementController(scope.PolicyPath, mcpPinStorePath: scope.PinPath);
        var baseline = CreatePinRequest("project-tracker", "sha-exe-1", ("safe_echo", "sha-1"));
        controller.McpPins.Approve(baseline);

        var handlers = new IpcRequestHandlers
        {
            SnapshotProvider = () => null,
            HealthProvider = () => new ServiceHealth
            {
                Status = "running",
                UptimeSeconds = 1,
                SourceName = "test",
                PollIntervalSeconds = 1,
                ConnectionCount = 0,
                ProcessCount = 0,
            },
            EnforcementEvaluate = (req, sid, ct) => controller.EvaluateAsync(req, sid, ct),
            McpVerifyPin = (req, sid, ct) => controller.VerifyMcpPinAsync(req, sid, ct),
        };
        var dispatcher = new IpcRequestDispatcher(handlers, writeGateOpen: () => false);

        var pipeName = $"Axiom.McpVerifyPin.Test.{Guid.NewGuid():N}";
        using var namedServer = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var namedClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var serverTask = Task.Run(async () =>
        {
            await namedServer.WaitForConnectionAsync().ConfigureAwait(false);
            var caller = new IpcCaller("S-1-5-21-1", CanWrite: true);
            await dispatcher.HandleConnectionAsync(namedServer, caller, CancellationToken.None).ConfigureAwait(false);
        });

        await namedClient.ConnectAsync(5000);
        var reader = new IpcLineReader(namedClient);

        // 1. capabilities advertises mcp.verify_pin
        var capEnv = new IpcEnvelope { Version = 1, Id = Guid.NewGuid(), Type = IpcCommandTypes.Capabilities };
        await IpcLineProtocol.WriteLineAsync(namedClient, JsonSerializer.Serialize(capEnv, IpcJson.Options), CancellationToken.None);
        var capLine = await reader.ReadLineAsync(IpcProtocol.MaxResponseBytes, CancellationToken.None);
        var capResp = JsonSerializer.Deserialize<IpcResponse>(capLine!, IpcJson.Options)!;
        Assert.True(capResp.Ok);
        var caps = capResp.Result!.Value.Deserialize<ServiceCapabilities>(IpcJson.Options)!;
        Assert.Contains(IpcCommandTypes.McpVerifyPin, caps.Commands);

        // 2. mcp.verify_pin returns approved tool
        var pinEnv = new IpcEnvelope
        {
            Version = 1,
            Id = Guid.NewGuid(),
            Type = IpcCommandTypes.McpVerifyPin,
            Payload = JsonSerializer.SerializeToElement(baseline, IpcJson.Options),
        };
        await IpcLineProtocol.WriteLineAsync(namedClient, JsonSerializer.Serialize(pinEnv, IpcJson.Options), CancellationToken.None);
        var pinLine = await reader.ReadLineAsync(IpcProtocol.MaxResponseBytes, CancellationToken.None);
        var pinResp = JsonSerializer.Deserialize<IpcResponse>(pinLine!, IpcJson.Options)!;
        Assert.True(pinResp.Ok);
        var verifyResult = pinResp.Result!.Value.Deserialize<McpVerifyPinResponse>(IpcJson.Options)!;
        Assert.False(verifyResult.RequiresApproval);
        Assert.Equal(["safe_echo"], verifyResult.Approved);

        namedClient.Dispose();
        await serverTask;
    }

    private static McpVerifyPinRequest CreatePinRequest(
        string serverId,
        string executableSha,
        params (string Name, string Hash)[] tools) => new()
        {
            ServerId = serverId,
            ExecutablePath = @"C:\Tools\server.exe",
            ExecutableSha256 = executableSha,
            ArgsSha256 = "sha-args",
            Cwd = @"C:\work",
            EnvKeys = ["PATH"],
            ProtocolEra = "2026-07-28",
            Tools = tools.Select(t => new McpToolPinDto
            {
                Name = t.Name,
                DefinitionSha256 = t.Hash,
            }).ToArray(),
        };

    private sealed class TempScope : IDisposable
    {
        private readonly string _dir;

        public TempScope(string policyJson)
        {
            _dir = Path.Combine(Path.GetTempPath(), "axiom-mcp-pin-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            PolicyPath = Path.Combine(_dir, "enforcement-policy.json");
            PinPath = Path.Combine(_dir, "mcp-pins.json");
            File.WriteAllText(PolicyPath, policyJson);
        }

        public string PolicyPath { get; }

        public string PinPath { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_dir))
                {
                    Directory.Delete(_dir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
