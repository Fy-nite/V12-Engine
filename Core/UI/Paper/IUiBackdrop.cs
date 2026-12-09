using System.Numerics;

namespace V12.Core.UI.Paper
{
    /// <summary>
    /// Optional opaque backdrop for the screen-space Paper pass. A normal game
    /// leaves this unset so the UI target stays transparent and composites over
    /// the 3D scene. An editor or tool registers it to own the whole screen.
    /// </summary>
    public interface IUiBackdrop
    {
        bool Enabled { get; }

        /// <summary>Straight RGBA, 0..1. Alpha is forced opaque by the renderer.</summary>
        Vector4 Color { get; }
    }

    public sealed class UiBackdrop : IUiBackdrop
    {
        public bool Enabled { get; set; }
        public Vector4 Color { get; set; } = new(0.08f, 0.09f, 0.10f, 1f);
    }
}
