using System;

namespace V12.Core.UI.Paper
{
    /// <summary>
    /// Optional host/UI font selection. A pak registers an implementation under
    /// the registry key <c>"IUIFontSource"</c>; the Paper renderer reads it and
    /// applies the font as its primary fallback. The interface deliberately
    /// carries only bytes or a path, so the engine never references a specific
    /// font toolkit.
    /// </summary>
    public interface IUIFontSource
    {
        /// <summary>Path to a TTF/OTF, normally a <c>v12://</c> asset URI.</summary>
        string? FontPath { get; }

        /// <summary>Raw font bytes. Wins over <see cref="FontPath"/> when set.</summary>
        byte[]? FontBytes { get; }

        /// <summary>Optional heavier face for titles and section headers. A
        /// source without one reuses <see cref="FontPath"/>.</summary>
        string? StrongFontPath => null;

        /// <summary>Raw bytes for the heavy face; wins over <see cref="StrongFontPath"/>.</summary>
        byte[]? StrongFontBytes => null;

        /// <summary>Optional monospace face for code and data fields. A source
        /// without one reuses <see cref="FontPath"/>.</summary>
        string? MonoFontPath => null;

        /// <summary>Raw bytes for the monospace face; wins over <see cref="MonoFontPath"/>.</summary>
        byte[]? MonoFontBytes => null;

        /// <summary>Increments whenever the font changes, so a renderer can avoid re-reading.</summary>
        long Version { get; }
    }

    /// <summary>Mutable default implementation for tools that let the user switch fonts.</summary>
    public sealed class UIFontSource : IUIFontSource
    {
        private string? _fontPath;
        private byte[]? _fontBytes;
        private string? _strongFontPath;
        private string? _monoFontPath;
        private long _version;

        public string? FontPath => _fontPath;
        public byte[]? FontBytes => _fontBytes;
        public string? StrongFontPath => _strongFontPath;
        public byte[]? StrongFontBytes => null;
        public string? MonoFontPath => _monoFontPath;
        public byte[]? MonoFontBytes => null;
        public long Version => _version;

        /// <summary>Raised on the thread that changed the font.</summary>
        public event Action? Changed;

        public void SetFontPath(string? path)
        {
            if (string.Equals(_fontPath, path, StringComparison.Ordinal) && _fontBytes == null)
                return;

            _fontPath = path;
            _fontBytes = null;
            _version++;
            Changed?.Invoke();
        }

        /// <summary>Select the face used for titles and section headers.</summary>
        public void SetStrongFontPath(string? path)
        {
            if (string.Equals(_strongFontPath, path, StringComparison.Ordinal))
                return;

            _strongFontPath = path;
            _version++;
            Changed?.Invoke();
        }

        /// <summary>Select the monospace face for code and data fields.</summary>
        public void SetMonoFontPath(string? path)
        {
            if (string.Equals(_monoFontPath, path, StringComparison.Ordinal))
                return;

            _monoFontPath = path;
            _version++;
            Changed?.Invoke();
        }

        public void SetFontBytes(byte[]? bytes)
        {
            _fontBytes = bytes;
            _fontPath = null;
            _version++;
            Changed?.Invoke();
        }

        public void Clear()
        {
            if (_fontPath == null && _fontBytes == null) return;
            _fontPath = null;
            _fontBytes = null;
            _version++;
            Changed?.Invoke();
        }
    }
}
