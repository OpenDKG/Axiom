// SPDX-License-Identifier: GPL-3.0-or-later
using Axiom.Infrastructure.Windows.Ipc;
using Xunit;

namespace Axiom.Infrastructure.Windows.Tests;

public sealed class WindowsPipeCallerPeerTests
{
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";
    private const string InstalledDir = @"C:\Program Files\Axiom";

    [Theory]
    [InlineData(@"C:\Program Files\Axiom\Axiom.Desktop.exe")]
    [InlineData(@"C:\Program Files\Axiom\Axiom.Setup.exe")]
    [InlineData(@"C:\Program Files\Axiom\Axiom.Service.exe")]
    [InlineData(@"C:\Program Files\Axiom\Axiom.McpGuard.exe")]
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Axiom\Axiom.Desktop.exe")]
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Axiom\Axiom-Setup.exe")]
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Axiom\Axiom.McpGuard.exe")]
    public void Installed_axiom_clients_in_service_directory_receive_write_access(string clientPath)
    {
        var caller = WindowsPipeCaller.ForPeer(Sid, clientPath, @"C:\Program Files\Axiom\Service");

        Assert.True(caller.CanWrite);
        Assert.Null(caller.WriteDenialReason);
        Assert.True(caller.CanReadPrivate);
        Assert.Equal(Sid, caller.Actor);
    }

    [Theory]
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Python\Python312\python.exe")]
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Axiom\evil.exe")]
    [InlineData(@"C:\Program Files\nodejs\node.exe")]
    [InlineData(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")]
    [InlineData(@"C:\Users\alice\Downloads\Axiom.Desktop.exe")]
    [InlineData(@"C:\Users\alice\Downloads\Axiom-Setup.exe")]
    [InlineData(@"C:\Program Files\Axiom\..\Evil\Axiom.Desktop.exe")]
    [InlineData(null)]
    [InlineData("")]
    public void Non_axiom_or_untrusted_same_user_processes_are_read_only(string? clientPath)
    {
        var caller = WindowsPipeCaller.ForPeer(Sid, clientPath, InstalledDir);

        Assert.False(caller.CanWrite);
        Assert.NotNull(caller.WriteDenialReason);
        Assert.True(caller.CanReadPrivate);
        Assert.Equal(Sid, caller.Actor);
    }

    [Fact]
    public void Elevated_installer_from_downloads_receives_write_access()
    {
        var caller = WindowsPipeCaller.ForPeer(
            Sid,
            @"C:\Users\alice\Downloads\Axiom-Setup.exe",
            InstalledDir,
            isElevatedAdmin: true);

        Assert.True(caller.CanWrite);
        Assert.Null(caller.WriteDenialReason);
        Assert.Equal(Sid, caller.Actor);
    }
}
