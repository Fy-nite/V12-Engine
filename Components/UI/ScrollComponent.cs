
using V12.Core;
using V12.Core.Core.Interfaces;

namespace V12.Components.UI;

/// <summary>
/// Marks an element as a scrollable region: frontends wrap its children in a
/// scroll container. The element's own size (LayoutElementComponent min or
/// preferred height, or FlexibleHeight inside a layout) bounds the viewport;
/// children that overflow it scroll vertically.
/// </summary>
    [ComponentEntry("UI", "Scroll", SingleInstance = true, SortOrder = 24, Icon = "box-archive")]
public class ScrollComponent : ComponentBase
{
    public override string Name => "Scroll";
    public override string Description => "Scrollable region for its children";

    public bool Vertical { get; set; } = true;
    public bool Horizontal { get; set; }

    /// <summary>Total rows in the scrolled content, and how many fit the
    /// viewport. Backends use these to draw a proportional scrollbar.</summary>
    public int ScrollItems { get; set; }
    public int ScrollVisible { get; set; }
    public int ScrollOffset { get; set; }
    public bool ShowScrollBar { get; set; }

    /// <summary>Wheel delta callback (logical units, positive = down). Hosts use
    /// it to move their own content offset; the backend only clips.</summary>
    [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
    public System.Action<float>? OnScroll { get; set; }

    public override IWorldElement BuildUI() => new Element();
}
