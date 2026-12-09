using System;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Rendering;
using V12.Core.UI;
using V12.Rendering;

namespace V12.Components.Renderables;

/// <summary>
/// A user-owned render texture living on an element: a CPU-writable pixel
/// array at a chosen size/format that materials sample as
/// <c>v12://RenderTextures/&lt;name&gt;</c>, and — with
/// <see cref="UseAsCameraTarget"/> — a target a view can render a camera into
/// by naming it in its Render View's Render Texture field.
/// </summary>
[ComponentEntry("RENDER", "Render Texture", SingleInstance = true, SortOrder = 7, Icon = "image")]
public sealed class RenderTextureComponent : ComponentBase
{
    private RenderTexture? _texture;
    private string _textureName = "";
    private int _width = 512;
    private int _height = 512;
    private TextureFormat _format = TextureFormat.Rgba8Srgb;
    private TextureColorSpace _colorSpace = TextureColorSpace.Srgb;
    private bool _useAsCameraTarget;

    public override string Name => "Render Texture";
    public override string Description => "CPU-writable texture, optionally a camera target";

    /// <summary>Registry name materials/views resolve. Empty uses the element's name.</summary>
    public string TextureName
    {
        get => _textureName;
        set { if (_textureName != value) { _textureName = value ?? ""; SyncTexture(); MarkDirty(); } }
    }

    public int Width
    {
        get => _width;
        set { int v = Math.Max(1, value); if (_width != v) { _width = v; SyncTexture(); MarkDirty(); } }
    }

    public int Height
    {
        get => _height;
        set { int v = Math.Max(1, value); if (_height != v) { _height = v; SyncTexture(); MarkDirty(); } }
    }

    public TextureFormat Format
    {
        get => _format;
        set { if (_format != value) { _format = value; SyncTexture(); MarkDirty(); } }
    }

    public TextureColorSpace ColorSpace
    {
        get => _colorSpace;
        set { if (_colorSpace != value) { _colorSpace = value; SyncTexture(); MarkDirty(); } }
    }

    /// <summary>True when views may render cameras into this texture.</summary>
    public bool UseAsCameraTarget
    {
        get => _useAsCameraTarget;
        set { if (_useAsCameraTarget != value) { _useAsCameraTarget = value; SyncTexture(); MarkDirty(); } }
    }

    /// <summary>The registered texture, once attached. Game code writes pixels here.</summary>
    public RenderTexture? Texture => _texture;

    public override void OnAttach(IWorldElement worldElement)
    {
        base.OnAttach(worldElement);
        SyncTexture();
    }

    public override void OnDetach(IWorldElement worldElement)
    {
        if (_texture != null)
        {
            GameRoot.Instance?.RenderTextures.Unregister(_texture);
            _texture = null;
        }
        base.OnDetach(worldElement);
    }

    private void SyncTexture()
    {
        var root = GameRoot.Instance;
        var owner = Owner;
        if (root == null || owner == null) return;

        string name = !string.IsNullOrWhiteSpace(_textureName)
            ? _textureName
            : owner.Name ?? "RenderTexture";

        if (_texture == null)
        {
            _texture = new RenderTexture(name, _width, _height, _format, _colorSpace, _useAsCameraTarget);
            root.RenderTextures.Register(_texture);
            return;
        }

        if (!string.Equals(_texture.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            var old = _texture;
            root.RenderTextures.Unregister(old);
            _texture = new RenderTexture(name, _width, _height, _format, _colorSpace, _useAsCameraTarget);
            if (old.Format == _format && old.Width == _width && old.Height == _height)
            {
                Array.Copy(old.Pixels, _texture.Pixels,
                    Math.Min(old.Pixels.Length, _texture.Pixels.Length));
                _texture.MarkDirty();
            }
            root.RenderTextures.Register(_texture);
            return;
        }

        if (_texture.Width != _width || _texture.Height != _height)
            _texture.Resize(_width, _height);
        if (_texture.Format != _format
            || _texture.ColorSpace != _colorSpace
            || _texture.UseAsCameraTarget != _useAsCameraTarget)
        {
            _texture.Reconfigure(_format, _colorSpace, _useAsCameraTarget);
        }
    }

    public override void BuildInspector(IInspector inspector)
    {
        inspector.Section("Render Texture");
        inspector.String("Name", () => TextureName, v => TextureName = v ?? "");
        inspector.Int("Width", () => Width, v => Width = v);
        inspector.Int("Height", () => Height, v => Height = v);
        inspector.Enum("Format", () => Format, v => Format = v);
        inspector.Enum("Color Space", () => ColorSpace, v => ColorSpace = v);
        inspector.Bool("Camera Target", () => UseAsCameraTarget, v => UseAsCameraTarget = v);
        inspector.ReadOnly("Sampled as", $"v12://RenderTextures/{(_texture?.Name ?? TextureName)}");
    }

    public override string ToString() =>
        $"RenderTexture({TextureName}, {Width}x{Height}, {Format}, cameraTarget={UseAsCameraTarget})";
}
