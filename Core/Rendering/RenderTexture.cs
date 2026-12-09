using System;
using V12.Rendering;

namespace V12.Core.Rendering;

/// <summary>A pixel rectangle in a <see cref="RenderTexture"/>.</summary>
public readonly record struct TextureRegion(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public int Right => X + Width;
    public int Bottom => Y + Height;

    public static TextureRegion Union(TextureRegion a, TextureRegion b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        int x = Math.Min(a.X, b.X);
        int y = Math.Min(a.Y, b.Y);
        return new TextureRegion(x, y,
            Math.Max(a.Right, b.Right) - x,
            Math.Max(a.Bottom, b.Bottom) - y);
    }
}

/// <summary>
/// A user-owned texture with a CPU pixel store: an arbitrary-size array at a
/// chosen resolution and pixel format that game/editor code can write colour
/// values into directly. Writes accumulate a dirty region; the producer
/// uploads only that region when the backend supports partial uploads
/// (<see cref="IPartialTextureUpload"/>), falling back to a full upload.
///
/// A texture can also be a camera target (<see cref="UseAsCameraTarget"/>):
/// views bound to it render into its render target, and sampling it (materials
/// via <c>v12://RenderTextures/&lt;name&gt;</c>) reads the camera image.
/// CPU writes to a camera-target texture need a partial-capable backend.
/// </summary>
public sealed class RenderTexture
{
    private byte[] _pixels;
    private TextureRegion _dirty;
    private TextureHandle _texture;
    private TextureHandle _sample;
    private RenderTargetHandle? _target;
    private IRenderer? _lastRenderer;
    private DeviceEpoch _epoch;
    private bool _gpuCreated;
    private bool _warnedNoPartial;

    public RenderTexture(
        string name,
        int width,
        int height,
        TextureFormat format = TextureFormat.Rgba8Srgb,
        TextureColorSpace colorSpace = TextureColorSpace.Srgb,
        bool useAsCameraTarget = false)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Render texture needs a name.", nameof(name));
        Name = name;
        Id = Guid.NewGuid();
        Format = format;
        ColorSpace = colorSpace;
        UseAsCameraTarget = useAsCameraTarget;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        _pixels = new byte[checked(Width * Height * BytesPerPixel)];
        _dirty = FullRegion;
    }

    public Guid Id { get; }
    public string Name { get; }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public TextureFormat Format { get; private set; }
    public TextureColorSpace ColorSpace { get; private set; }
    public bool UseAsCameraTarget { get; private set; }

    /// <summary>CPU pixel store, row-major at <see cref="RowPitch"/> bytes per row.
    /// Write freely, then <see cref="MarkDirty()"/> (or a region) so the change uploads.</summary>
    public byte[] Pixels => _pixels;

    public int BytesPerPixel => Format switch
    {
        TextureFormat.R8Unorm => 1,
        TextureFormat.Rgba16Float => 8,
        TextureFormat.Rgba32Float => 16,
        _ => 4,
    };

    public int RowPitch => Width * BytesPerPixel;

    public bool IsDirty => !_dirty.IsEmpty;
    public TextureRegion DirtyRegion => _dirty;
    private TextureRegion FullRegion => new(0, 0, Width, Height);

    internal bool HasGpu => _gpuCreated;

    /// <summary>The handle to sample: the camera target's texture when this is a
    /// camera target, otherwise the CPU-uploaded texture.</summary>
    public TextureHandle TextureHandle => UseAsCameraTarget ? _sample : _texture;

    public RenderTargetHandle? RenderTargetHandle => _target;

    private bool Is8Bit => Format is TextureFormat.R8Unorm or TextureFormat.Rgba8Unorm or TextureFormat.Rgba8Srgb;

    // ── CPU writes ──────────────────────────────────────────────────────────

    public void Clear(byte r, byte g, byte b, byte a)
    {
        Require8Bit(nameof(Clear));
        for (int i = 0; i < _pixels.Length; i += BytesPerPixel)
        {
            _pixels[i] = r;
            if (BytesPerPixel == 4)
            {
                _pixels[i + 1] = g;
                _pixels[i + 2] = b;
                _pixels[i + 3] = a;
            }
        }
        _dirty = FullRegion;
    }

    public void SetPixel(int x, int y, byte r, byte g, byte b, byte a)
    {
        Require8Bit(nameof(SetPixel));
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
        int o = y * RowPitch + x * BytesPerPixel;
        _pixels[o] = r;
        if (BytesPerPixel == 4)
        {
            _pixels[o + 1] = g;
            _pixels[o + 2] = b;
            _pixels[o + 3] = a;
        }
        MarkDirty(new TextureRegion(x, y, 1, 1));
    }

    /// <summary>Fill a rectangle with one 8-bit colour. Clipped to bounds.</summary>
    public void FillRect(int x, int y, int width, int height, byte r, byte g, byte b, byte a)
    {
        Require8Bit(nameof(FillRect));
        var region = Clamp(new TextureRegion(x, y, width, height));
        if (region.IsEmpty) return;
        for (int row = region.Y; row < region.Bottom; row++)
        {
            int o = row * RowPitch + region.X * BytesPerPixel;
            for (int col = 0; col < region.Width; col++, o += BytesPerPixel)
            {
                _pixels[o] = r;
                if (BytesPerPixel == 4)
                {
                    _pixels[o + 1] = g;
                    _pixels[o + 2] = b;
                    _pixels[o + 3] = a;
                }
            }
        }
        MarkDirty(region);
    }

    /// <summary>Write raw format bytes: <paramref name="rows"/> holds
    /// <paramref name="height"/> tightly packed rows of <paramref name="width"/>
    /// pixels. Clipped to bounds.</summary>
    public void SetPixels(int x, int y, int width, int height, ReadOnlySpan<byte> rows)
    {
        if (width <= 0 || height <= 0) return;
        var region = Clamp(new TextureRegion(x, y, width, height));
        if (region.IsEmpty) return;

        int srcPitch = width * BytesPerPixel;
        if (rows.Length < srcPitch * height)
            throw new ArgumentException(
                $"Expected at least {srcPitch * height} bytes for {width}x{height} at {BytesPerPixel}bpp, got {rows.Length}.",
                nameof(rows));

        int srcRow0 = region.Y - y;
        int srcCol0 = region.X - x;
        for (int row = 0; row < region.Height; row++)
        {
            int src = (srcRow0 + row) * srcPitch + srcCol0 * BytesPerPixel;
            int dst = (region.Y + row) * RowPitch + region.X * BytesPerPixel;
            rows.Slice(src, region.Width * BytesPerPixel)
                .CopyTo(_pixels.AsSpan(dst));
        }
        MarkDirty(region);
    }

    public void MarkDirty() => _dirty = FullRegion;

    public void MarkDirty(TextureRegion region)
    {
        var clamped = Clamp(region);
        if (!clamped.IsEmpty)
            _dirty = TextureRegion.Union(_dirty, clamped);
    }

    public void Resize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == Width && height == Height) return;

        var next = new byte[checked(width * height * BytesPerPixel)];
        int copyW = Math.Min(Width, width) * BytesPerPixel;
        int copyH = Math.Min(Height, height);
        for (int row = 0; row < copyH; row++)
            Array.Copy(_pixels, row * RowPitch, next, row * width * BytesPerPixel, copyW);

        DestroyGpuBestEffort();
        _pixels = next;
        Width = width;
        Height = height;
        _dirty = FullRegion;
    }

    /// <summary>Change format/colour space/camera-target role. GPU resources are
    /// recreated lazily on next use; CPU pixels are reinterpreted (cleared).</summary>
    public void Reconfigure(
        TextureFormat format, TextureColorSpace colorSpace, bool useAsCameraTarget)
    {
        if (format == Format && colorSpace == ColorSpace && useAsCameraTarget == UseAsCameraTarget)
            return;

        DestroyGpuBestEffort();
        Format = format;
        ColorSpace = colorSpace;
        UseAsCameraTarget = useAsCameraTarget;
        _pixels = new byte[checked(Width * Height * BytesPerPixel)];
        _dirty = FullRegion;
        _warnedNoPartial = false;
    }

    // ── GPU lifecycle (driven by the frame producer) ────────────────────────

    public TextureHandle EnsureSampleHandle(IRenderer renderer)
    {
        EnsureGpu(renderer);
        return TextureHandle;
    }

    public RenderTargetHandle EnsureRenderTarget(IRenderer renderer)
    {
        if (!UseAsCameraTarget)
            throw new InvalidOperationException(
                $"Render texture '{Name}' is not a camera target; enable UseAsCameraTarget first.");
        EnsureGpu(renderer);
        return _target!.Value;
    }

    /// <summary>Upload the dirty region (partial when the backend supports it).</summary>
    public void UploadDirty(IRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (!IsDirty && _gpuCreated)
            return;

        EnsureGpu(renderer);
        if (!IsDirty)
            return; // creation just uploaded the full CPU image

        var region = Clamp(_dirty);

        if (UseAsCameraTarget)
        {
            if (renderer is IPartialTextureUpload partial)
            {
                partial.UpdateTextureRegion(_sample, RegionData(region), region.X, region.Y);
            }
            else if (!_warnedNoPartial)
            {
                _warnedNoPartial = true;
                GameRoot.Log?.Warning(
                    "[RenderTexture] '{Name}' is a camera target but this backend has no partial " +
                    "texture upload; CPU writes are not visible in it.",
                    Name);
            }
        }
        else if (!region.Equals(FullRegion) && renderer is IPartialTextureUpload partial)
        {
            partial.UpdateTextureRegion(_texture, RegionData(region), region.X, region.Y);
        }
        else
        {
            renderer.UpdateTexture(_texture, FullData(TextureUsage.Sampled));
        }

        _dirty = default;
    }

    public void DestroyGpu(IRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        try
        {
            if (_target is { } target)
                renderer.DestroyRenderTarget(target);
            else if (_texture.Value.Id != 0)
                renderer.DestroyTexture(_texture);
        }
        catch (Exception)
        {
            // Device may already be gone; dropping handles below is enough.
        }

        _target = null;
        _texture = default;
        _sample = default;
        _gpuCreated = false;
    }

    private void EnsureGpu(IRenderer renderer)
    {
        _lastRenderer = renderer;
        SyncEpoch(renderer);

        if (UseAsCameraTarget)
        {
            if (_target == null)
            {
                _target = renderer.CreateRenderTarget(new RenderTargetDesc(
                    Width, Height,
                    ColorFormat: Format,
                    Depth: true,
                    Transparent: false));
                _sample = renderer.GetRenderTargetTexture(_target.Value);
                _texture = default;
                _gpuCreated = true;
            }
        }
        else if (_texture.Value.Id == 0)
        {
            _texture = renderer.CreateTexture(FullData(TextureUsage.Sampled));
            _gpuCreated = true;
            _dirty = default; // creation uploaded the current pixels
        }
    }

    private void SyncEpoch(IRenderer renderer)
    {
        var epoch = (renderer as IRendererLifecycle)?.CurrentEpoch ?? _epoch;
        if (_gpuCreated && epoch != _epoch)
        {
            _target = null;
            _texture = default;
            _sample = default;
            _gpuCreated = false;
        }
        _epoch = epoch;
    }

    private void DestroyGpuBestEffort()
    {
        if (_lastRenderer != null && _gpuCreated)
            DestroyGpu(_lastRenderer);
        else
        {
            _target = null;
            _texture = default;
            _sample = default;
            _gpuCreated = false;
        }
        _lastRenderer = null;
    }

    private TextureRegion Clamp(TextureRegion region)
    {
        int x = Math.Max(0, region.X);
        int y = Math.Max(0, region.Y);
        int right = Math.Min(Width, region.Right);
        int bottom = Math.Min(Height, region.Bottom);
        return right <= x || bottom <= y
            ? default
            : new TextureRegion(x, y, right - x, bottom - y);
    }

    private void Require8Bit(string operation)
    {
        if (!Is8Bit)
            throw new InvalidOperationException(
                $"{operation} needs an 8-bit format (R8/Rgba8); '{Name}' is {Format}. Use SetPixels for raw data.");
    }

    private TextureData FullData(TextureUsage usage) => new(
        TextureDimension.Texture2D,
        Width, Height,
        1, 1,
        Format, ColorSpace, usage,
        new[]
        {
            new TextureSubresource(0, 0, RowPitch, _pixels.Length, _pixels),
        });

    private TextureData RegionData(TextureRegion region)
    {
        int bpp = BytesPerPixel;
        var bytes = new byte[region.Width * region.Height * bpp];
        for (int row = 0; row < region.Height; row++)
        {
            int src = (region.Y + row) * RowPitch + region.X * bpp;
            Array.Copy(_pixels, src, bytes, row * region.Width * bpp, region.Width * bpp);
        }

        return new TextureData(
            TextureDimension.Texture2D,
            region.Width, region.Height,
            1, 1,
            Format, ColorSpace,
            TextureUsage.Sampled | TextureUsage.RenderTarget,
            new[]
            {
                new TextureSubresource(0, 0, region.Width * bpp, bytes.Length, bytes),
            });
    }
}
