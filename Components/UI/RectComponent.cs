using System;
using MongoDB.Bson.Serialization.Attributes;
using V12.Core;
using V12.Core.Core.Interfaces;

namespace V12.Components.UI
{
    [ComponentEntry("UI", "Rect", SingleInstance = true, SortOrder = 19, Icon = "square")]
    public class RectComponent : ComponentBase
    {
        public override string Name => "Rect";
        public override string Description => "Rectangular UI region";

        public float Width { get; set; }
        public float Height { get; set; }
        public string BackgroundColor { get; set; } = string.Empty;
        public float CornerRadius { get; set; }

        /// <summary>Outline thickness in pixels. 0 draws no outline.</summary>
        public float BorderWidth { get; set; }
        /// <summary>Outline colour as "#rrggbb". Empty uses the palette border.</summary>
        public string BorderColor { get; set; } = string.Empty;

        /// <summary>Place the rect at (OffsetX, OffsetY) inside its parent's content
        /// box instead of letting the parent's layout position it. Used for menus,
        /// tooltips and other popovers that hang off an anchor element.</summary>
        public bool Absolute { get; set; }
        public float OffsetX { get; set; }
        public float OffsetY { get; set; }

        /// <summary>Optional click handler. A rect that paints a row or a tile is
        /// the natural hit target for it; nesting a transparent button on top
        /// makes the click area depend on layout order.</summary>
        [BsonIgnore]
        public Action? OnClick { get; set; }

        /// <summary>Free drag callback with the pointer position in layout
        /// units. Panels use it for drag-and-drop (reparent a hierarchy row by
        /// dragging it onto another). Null on hosts whose backend does not
        /// report drags; a rect without these behaves as before.</summary>
        [BsonIgnore]
        public Action<float, float>? OnDragStart { get; set; }

        [BsonIgnore]
        public Action<float, float>? OnDragging { get; set; }

        [BsonIgnore]
        public Action<float, float>? OnDragEnd { get; set; }

        public void InvokeClick() => OnClick?.Invoke();

        public override IWorldElement BuildUI()
        {
            return new Element();
        }
    }
}

