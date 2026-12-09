using V12.Core.Rendering;

namespace V12.Core.Interfaces
{
    /// <summary>
    /// A UI renderer backend used by hosts that keep the captured-UI path. V12
    /// captures the current UI tree — screen-space <c>CanvasComponent</c> subtrees
    /// and their widget components — into a <see cref="UIFrame"/>; the host asks
    /// for one with <c>GameRoot.CaptureUI()</c> and calls <see cref="ApplyUI"/>.
    /// The backend reconciles its own retained UI (by element id) rather than
    /// walking the world tree itself.
    ///
    /// This is no longer wired into <c>GameRoot.V12Tick</c>: a frame pipeline
    /// (<see cref="V12.Core.Rendering.IRenderFramePipeline"/>) owns the capture
    /// and hand-off. New backends consume UI as ordinary draw items in a
    /// <c>RenderFrame</c> and do not implement this.
    /// </summary>
    public interface IUIRenderer
    {
        /// <summary>
        /// Process the UI description V12 captured for this frame. Called on the render/main
        /// thread, once per dirty frame. Implementations should create/update/destroy their
        /// controls keyed by <see cref="UINode.Id"/>.
        /// </summary>
        void ApplyUI(UIFrame frame);

        /// <summary>Per-frame tick for the host's own UI loop.</summary>
        void step();
    }
}
