namespace V12.Core.UI.Paper
{
    /// <summary>
    /// Optional renderer probe: the size a dock panel's body was laid out at on
    /// the last draw. A panel body is the area below the tab bar, which is what
    /// a tab page needs to size its own content to the live dock instead of a
    /// baked guess.
    ///
    /// The Paper renderer registers itself as <c>"IDockPanelMetrics"</c>. A host
    /// that does not implement it simply reports false and callers fall back to
    /// their own estimate.
    /// </summary>
    public interface IDockPanelMetrics
    {
        /// <summary>
        /// Body size in layout pixels for a dock panel element, as of the last
        /// draw. Returns false when that panel has not been drawn yet, is not
        /// docked, or the host has no dock.
        /// </summary>
        bool TryGetPanelBodySize(long panelElementId, out float width, out float height);
    }
}
