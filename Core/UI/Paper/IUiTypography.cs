namespace V12.Core.UI.Paper
{
    /// <summary>
    /// Optional typography control for the Paper UI. The renderer registers
    /// itself as <c>"IUiTypography"</c>; a tool can scale all UI text without
    /// changing layout sizes. 1 keeps the authored sizes.
    /// </summary>
    public interface IUiTypography
    {
        float FontScale { get; set; }
    }
}
