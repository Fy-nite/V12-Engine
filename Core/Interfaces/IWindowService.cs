namespace V12.Core.Interfaces
{
    /// <summary>
    /// Renderer-neutral window chrome. A host registers an implementation under
    /// the registry key <c>"IWindowService"</c>; a pak can then name its game and
    /// set its icon without knowing whether the backend is Godot, MonoGame or a
    /// headless shell.
    /// </summary>
    public interface IWindowService
    {
        /// <summary>The current title, when the host can report it.</summary>
        string? Title { get; }

        /// <summary>Set the window title. No-op on hosts without a window.</summary>
        void SetTitle(string title);

        /// <summary>
        /// Set the window icon from a <c>v12://</c> or absolute image path.
        /// Null or an unreadable image leaves the current icon unchanged.
        /// </summary>
        void SetIcon(string? iconPath);

        /// <summary>Current drawable width in pixels, or 0 when unknown.</summary>
        int Width => 0;

        /// <summary>Current drawable height in pixels, or 0 when unknown.</summary>
        int Height => 0;

        /// <summary>
        /// Ask the host to resize the window. This only changes the window;
        /// the UI design surface is mapped by
        /// <see cref="V12.Rendering.IUiPresentation"/>. Returns false when the
        /// host cannot resize or the values are invalid.
        /// </summary>
        bool TrySetResolution(int width, int height) => false;
    }
}
