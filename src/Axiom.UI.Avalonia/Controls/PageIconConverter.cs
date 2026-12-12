// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Axiom.Presentation;

namespace Axiom.UI.Avalonia.Controls;

/// <summary>
/// Maps a <see cref="PageViewModel"/> to its crisp cross-platform vector <see cref="Geometry"/>
/// from <c>Themes/AxiomIcons.axaml</c>.
/// </summary>
public sealed class PageIconConverter : IValueConverter
{
    public static PageIconConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value switch
        {
            PageViewModel page => ResolveKey(page.Title, page.Glyph),
            string title => ResolveKey(title, null),
            _ => "Axiom.Icon.Overview",
        };

        if (Application.Current is { } app &&
            app.TryFindResource(key, app.ActualThemeVariant, out var resource) &&
            resource is Geometry geometry)
        {
            return geometry;
        }

        return null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string ResolveKey(string? title, string? glyph)
    {
        return title switch
        {
            "Home" or "Mini" => "Axiom.Icon.Home",
            "Agent Dashboard" => "Axiom.Icon.AgentDashboard",
            "Agent Protection" => "Axiom.Icon.Agents",
            "Agent Health" => "Axiom.Icon.AgentHealth",
            "Agent Activity" => "Axiom.Icon.AgentStats",
            "AI Analyst" => "Axiom.Icon.AiAnalyst",
            "Network Dashboard" => "Axiom.Icon.Overview",
            "Network Control" => "Axiom.Icon.Firewall",
            "Live Connections" => "Axiom.Icon.Connections",
            "Applications" => "Axiom.Icon.Apps",
            "Network Events" => "Axiom.Icon.Events",
            "Privacy Dashboard" or "Privacy Shield" => "Axiom.Icon.Privacy",
            "Integrations" => "Axiom.Icon.Integrations",
            "Settings" => "Axiom.Icon.Settings",
            "Help & Support" => "Axiom.Icon.Support",
            "About Axiom" or "ThreatShield Dashboard" => "Axiom.Icon.ShieldCheck",
            _ => glyph switch
            {
                "H" or "M" => "Axiom.Icon.Home",
                "F" => "Axiom.Icon.Firewall",
                "C" => "Axiom.Icon.Connections",
                "A" => "Axiom.Icon.Apps",
                "E" => "Axiom.Icon.Events",
                "P" => "Axiom.Icon.Privacy",
                "G" => "Axiom.Icon.Settings",
                "I" => "Axiom.Icon.AiAnalyst",
                _ => "Axiom.Icon.Overview",
            },
        };
    }
}
