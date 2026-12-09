namespace V12.Core.Interfaces
{
    /// <summary>
    /// Renderer-neutral runtime performance controls. A host registers an
    /// implementation under the registry key <c>"IPerformanceSettings"</c>; a
    /// game then reaches it through <see cref="V12.Core.GameRoot.PerformanceSettings"/>
    /// without referencing the backend.
    ///
    /// The service is optional. A headless or minimal host can leave it
    /// unregistered, so always null-check.
    /// </summary>
    public interface IPerformanceSettings
    {
        /// <summary>
        /// Target render rate. 0 means uncapped. A host that cannot change the
        /// rate reports its current value and ignores the setter.
        /// </summary>
        int TargetFps { get; set; }

        /// <summary>
        /// Whether vertical sync is requested. Best effort: hosts that cannot
        /// change it report the current state and ignore the setter.
        /// </summary>
        bool VSyncEnabled { get; set; }
    }
}
