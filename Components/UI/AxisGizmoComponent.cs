using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Rendering;

namespace V12.Components.UI
{
    /// <summary>
    /// Orientation gizmo for a viewport. The owner fills the viewport rect and a
    /// pak component writes the three camera-relative axis directions (screen
    /// space, y-up) into <see cref="Axes"/> each frame. The renderer draws them
    /// as a small tri-colour axis cross in the element's top-right corner.
    /// </summary>
    [ComponentEntry("UI", "Axis Gizmo", SingleInstance = true, SortOrder = 27, Icon = "compass")]
    public class AxisGizmoComponent : ComponentBase
    {
        public override string Name => "Axis Gizmo";
        public override string Description => "Viewport orientation gizmo";

        /// <summary>Six floats: X.xy, Y.xy, Z.xy in screen space (y up).</summary>
        public float[] Axes { get; set; } = new float[6];

        /// <summary>Arm length in pixels.</summary>
        public float Radius { get; set; } = 26f;

        public override IWorldElement BuildUI() => new Element();
    }
}
