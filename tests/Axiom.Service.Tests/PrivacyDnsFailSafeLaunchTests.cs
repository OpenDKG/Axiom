// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Axiom.Infrastructure.Windows;
using Xunit;

namespace Axiom.Service.Tests;

public sealed class PrivacyDnsFailSafeLaunchTests
{
    [Fact]
    public void Fail_safe_powershell_is_started_from_system32_by_absolute_path()
    {
        var start = PrivacyDnsFailSafe.CreateHiddenPowerShellStart("Write-Output 1");

        Assert.True(Path.IsPathFullyQualified(start.FileName));
        Assert.Equal(WindowsSystemExecutables.PowerShell, start.FileName, ignoreCase: true);
        Assert.StartsWith(Environment.SystemDirectory, start.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.False(start.UseShellExecute);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("Write-Output 1"));
        Assert.EndsWith($"-EncodedCommand {encoded}", start.Arguments, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Tailscale", "Tailscale Tunnel")]
    [InlineData("ProtonVPN", "ProtonVPN Tunnel")]
    [InlineData("Mullvad", "WireGuard Tunnel")]
    [InlineData("OpenVPN Wintun", "Wintun Userspace Tunnel")]
    [InlineData("NordLynx", "NordLynx Tunnel")]
    [InlineData("Corporate VPN", "Cisco AnyConnect Secure Mobility Client")]
    [InlineData("Corp", "Palo Alto GlobalProtect Virtual Adapter")]
    public void Active_vpn_adapters_are_detected_by_name_or_description(string name, string description)
    {
        Assert.True(PrivacyDnsFailSafe.IsVpnAdapter(
            name,
            description,
            NetworkInterfaceType.Ethernet,
            OperationalStatus.Up,
            [IPAddress.Parse("100.122.20.60")]));
    }

    [Fact]
    public void Generic_up_tunnel_with_routable_ip_is_detected_as_vpn_while_link_local_and_down_adapters_are_ignored()
    {
        Assert.True(PrivacyDnsFailSafe.IsVpnAdapter(
            "CustomTun0",
            "Generic Virtual Tunnel",
            NetworkInterfaceType.Tunnel,
            OperationalStatus.Up,
            [IPAddress.Parse("10.200.0.2")]));

        // Link-local-only tunnel (e.g. Teredo/isatap) must not trigger VPN deferral.
        Assert.False(PrivacyDnsFailSafe.IsVpnAdapter(
            "Teredo",
            "Teredo Tunneling Pseudo-Interface",
            NetworkInterfaceType.Tunnel,
            OperationalStatus.Up,
            [IPAddress.Parse("fe80::1")]));

        // Disconnected/Down VPN adapter must not trigger VPN deferral.
        Assert.False(PrivacyDnsFailSafe.IsVpnAdapter(
            "Tailscale",
            "Tailscale Tunnel",
            NetworkInterfaceType.Tunnel,
            OperationalStatus.Down,
            [IPAddress.Parse("100.122.20.60")]));

        // Standard Ethernet / Wi-Fi / Loopback adapters must not trigger VPN deferral.
        Assert.False(PrivacyDnsFailSafe.IsVpnAdapter(
            "Ethernet",
            "Realtek PCIe GbE Family Controller",
            NetworkInterfaceType.Ethernet,
            OperationalStatus.Up,
            [IPAddress.Parse("192.168.1.50")]));
        Assert.False(PrivacyDnsFailSafe.IsVpnAdapter(
            "Loopback",
            "Software Loopback Interface",
            NetworkInterfaceType.Loopback,
            OperationalStatus.Up,
            [IPAddress.Loopback]));
    }
}
