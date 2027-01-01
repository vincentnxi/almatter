namespace Almatter.App.Models;

/// <summary>
/// The extra colours of a theme drawn in relief (Cadran): keys with a
/// thickness, hollows, and the shadow the sidebar and the headers cast. Null
/// on every other theme (<see cref="ThemeDefinition.Relief"/>), which then
/// keeps Almatter's flat drawing. Colours are "#RRGGBB" or "#AARRGGBB".
///
/// Performance mode keeps the theme's colours and drops the relief, like any
/// other shadow: see ThemeResources.ApplyRelief.
/// </summary>
public sealed record ReliefColors
{
    /// <summary>The channel's and the thread's header, a step apart from the conversation.</summary>
    public required string Header { get; init; }

    /// <summary>The shadow at the sidebar's edge, and the headers' (the same one at three quarters).</summary>
    public required string SidebarCast { get; init; }
    public required string HeaderCast { get; init; }

    /// <summary>The sidebar's grid of dots, at its strongest (see DotGrid).</summary>
    public required string Dots { get; init; }

    /// <summary>A sidebar key: the light along its top, and its side seen from above.</summary>
    public required string KeyTop { get; init; }
    public required string KeySide { get; init; }
    public required string SelectedKeyTop { get; init; }

    /// <summary>The selected row's lamp: its dish, shaded above and lit below, and the glow on its walls.</summary>
    public required string LampDish { get; init; }
    public required string LampLip { get; init; }
    public required string LampGlow { get; init; }

    /// <summary>A hollow (composer, search field): shade under its top edge, outline, light on its bottom edge.</summary>
    public required string WellShade { get; init; }
    public required string WellLine { get; init; }
    public required string WellEdge { get; init; }

    /// <summary>Small keys on the conversation: reactions, and the composer's tools under the pointer.</summary>
    public required string Key { get; init; }
    public required string KeyEdge { get; init; }

    /// <summary>A key held down: the reader's own reaction.</summary>
    public required string Latched { get; init; }
    public required string LatchedInk { get; init; }

    /// <summary>The Send key.</summary>
    public required string SendTop { get; init; }
    public required string SendBottom { get; init; }
    public required string SendSide { get; init; }
    public required string SendInk { get; init; }

    /// <summary>A menu or panel lying over the window, and the same opened from the sidebar with its own keys.</summary>
    public required string Plate { get; init; }
    public required string SidebarPlate { get; init; }
    public required string SidebarPlateKey { get; init; }

    /// <summary>"Retirer ce serveur" in the sidebar's menu: the theme's own red is too dark there.</summary>
    public required string SidebarDanger { get; init; }

    /// <summary>The tint of a message naming the reader.</summary>
    public required string Mention { get; init; }
}
