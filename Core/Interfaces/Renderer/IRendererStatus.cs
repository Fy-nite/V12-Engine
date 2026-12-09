using V12.Core.Interfaces.Renderer;

namespace V12.Core.Interfaces
{
    /// <summary>
    /// Probe surface for a renderer backend. This is deliberately separate from
    /// <see cref="V12.Rendering.IRenderer"/>: the frame contract is push-based,
    /// while these are the counters and window facts a tool or a host wants to
    /// ask about whichever backend happens to be connected.
    ///
    /// The engine never requires this. A backend implements it when it can answer
    /// honestly; callers probe with <c>is IRendererStatus</c> and fall back.
    /// </summary>
    public interface IRendererStatus
    {
        /// <summary>Backend-reported frames per second, or 0 when unknown.</summary>
        int GetFPS();

        /// <summary>Backend counters for inspectors and dashboards.</summary>
        RendererInfo GetAllInfo();

        /// <summary>Current drawable width in pixels.</summary>
        int GetScreenWidth();

        /// <summary>Current drawable height in pixels.</summary>
        int GetScreenHeight();

        /// <summary>
        /// Host hint: true when the backend wants the pointer captured. It is not
        /// a device fact, but it lived on the old probe surface and hosts still
        /// coordinate capture through it.
        /// </summary>
        bool LockMouse { get; set; }
    }
}
