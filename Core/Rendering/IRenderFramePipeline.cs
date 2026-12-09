namespace V12.Core.Rendering
{
    /// <summary>
    /// Host-owned capture surface for the frame pipeline. A host builds its
    /// pipeline from this instead of receiving the whole <c>GameRoot</c>, so a
    /// renderer-side project never needs an engine reference just to capture.
    ///
    /// This interface is engine-side. Renderers still receive only a
    /// <c>RenderFrameLease</c> through <c>V12.Rendering.IRenderer</c>.
    /// </summary>
    public interface IRenderFrameSource
    {
        /// <summary>Consume the "3D scene changed" flag.</summary>
        bool ConsumeRenderDirty();

        /// <summary>Consume the "UI model changed" flag.</summary>
        bool ConsumeUiDirty();

        /// <summary>Request another frame, used when a frame could not be built.</summary>
        void MarkRenderDirty();

        /// <summary>Capture the immutable 3D frame snapshot.</summary>
        FrameSnapshot CaptureFrame();
    }

    /// <summary>
    /// Host-supplied presentation step. <see cref="GameRoot.V12Tick"/> runs the
    /// fixed-step simulation first, then calls <see cref="Render"/> exactly once
    /// for the frame. The engine owns no renderer, packet feed or UI hand-off;
    /// the host composes those however its backend needs them.
    ///
    /// A host pipeline reads <see cref="IRenderFrameSource"/> through its own
    /// constructor/state. The engine never hands the pipeline a
    /// <c>GameRoot</c>, and renderers never see either type.
    /// </summary>
    public interface IRenderFramePipeline
    {
        /// <summary>
        /// Capture and present one frame. Called on the thread that drives
        /// <see cref="GameRoot.V12Tick"/>; a backend that needs its own render
        /// thread must marshal internally.
        /// </summary>
        void Render(float deltaTime);
    }
}
