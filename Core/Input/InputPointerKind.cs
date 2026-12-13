namespace V12.Core.Input
{
    /// <summary>Which device produced a pointer event.</summary>
    public enum InputPointerKind
    {
        /// <summary>No pointer device has reported yet.</summary>
        Unknown,
        Mouse,
        Touch,
        /// <summary>Pen tablet or stylus. Pressure and tilt are meaningful.</summary>
        Pen,
    }
}
