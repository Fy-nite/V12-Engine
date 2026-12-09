using System;
using V12.Core;
using V12.Core.Core.Interfaces;

namespace V12.Components.UI
{
    [ComponentEntry("UI", "Icon", SingleInstance = true, SortOrder = 18, Icon = "star")]
    public class IconComponent : ComponentBase
    {
        public override string Name => "Icon";
        public override string Description => "Icon glyph";

        public string Icon { get; set; } = string.Empty;
        public float Size { get; set; } = 16f;

        /// <summary>Optional "#rrggbb" tint applied to the icon's pixels. Empty
        /// draws the source as-is; monochrome icon sets are meant to be tinted.</summary>
        public string Tint { get; set; } = string.Empty;

        /// <summary>Invoked when the icon is clicked. Icons are small hit targets,
        /// so keep the action toggles (expand, visibility) rather than navigation.</summary>
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        public Action? OnClick { get; set; }
        public override IWorldElement BuildUI()
        {
            return new Element();
        }
    }
}

