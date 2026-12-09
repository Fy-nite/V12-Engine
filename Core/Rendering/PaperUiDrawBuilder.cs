using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using V12.Core.UI.Paper;
using V12.Rendering;

namespace V12.Core.Rendering;

/// <summary>
/// Converts Paper's CPU draw calls into ordinary screen-space UI draw items.
/// The UI shader URI is resolved through the shader asset registry, so Paper
/// never needs to know about backend shader enums.
/// </summary>
internal sealed class PaperUiDrawBuilder
{
    private sealed class UiMeshState
    {
        public int Hash;
        public MeshHandle Handle;
    }

    private sealed class UiMaterialState
    {
        public int Hash;
        public MaterialHandle Handle;
    }

    private readonly RendererResourceCache _resources;
    private readonly Dictionary<(long ViewId, int DrawIndex), UiMeshState> _meshCache = new();
    private readonly Dictionary<(long ViewId, int DrawIndex, string Uri), UiMaterialState> _materialCache = new();
    private readonly HashSet<int> _activeDraws = new();
    private readonly List<int> _removeDraws = new();
    private readonly List<(long ViewId, int DrawIndex, string Uri)> _removeMaterials = new();

    // Memo of the last Append result, keyed by PaperFrame identity. Paper
    // allocates a fresh PaperFrame per layout, so the same instance means
    // the same UI: re-adding the cached view/items (and touching their
    // handles so the resource cache does not retire them) is exact, and
    // skips the per-mesh hash walk that otherwise runs on every submitted
    // frame however large the UI is.
    private PaperFrame? _memoFrame;
    private int _memoWidth;
    private int _memoHeight;
    private RenderTargetHandle? _memoTarget;
    private Vector4 _memoClear;
    private long _memoShapeVersion;
    private long _memoTextVersion;
    private RenderView _memoView;
    private readonly List<DrawItem> _memoItems = new();
    private bool _memoValid;

    /// <summary>
    /// The 1x1 white texture every untextured UI draw falls back to. The GPU
    /// handle is never cached here: <see cref="RendererResourceCache"/> retires a
    /// texture after a frame without use, and the handle would then be stale.
    /// </summary>
    private static readonly TextureData WhiteTextureData = new(
        TextureDimension.Texture2D,
        1,
        1,
        1,
        1,
        TextureFormat.Rgba8Unorm,
        TextureColorSpace.Linear,
        TextureUsage.Sampled,
        new[] { new TextureSubresource(0, 0, 4, 4, new byte[] { 255, 255, 255, 255 }) });

    public PaperUiDrawBuilder(RendererResourceCache resources)
    {
        _resources = resources;
    }

    /// <summary>
    /// Resolves a render-target view id to its GPU texture. Used when Paper
    /// draws a viewport surface; returning null falls back to white.
    /// </summary>
    public Func<long, TextureHandle?>? ViewTextureProvider { get; set; }

    /// <summary>
    /// Emits the screen-space UI as ordinary draw items.
    /// </summary>
    /// <param name="context">Captured Paper frame plus the surface size in pixels.</param>
    /// <param name="target">Engine-owned target to render into, or null to draw
    /// into the host's presentation surface.</param>
    /// <param name="builder">Frame under construction.</param>
    public void Append(UiFrameContext context, RenderTargetHandle? target, RenderFrameBuilder builder)
    {
        var frame = context.Screen;
        int width = Math.Max(1, context.PixelWidth > 0 ? context.PixelWidth
            : context.Width > 0 ? context.Width : frame.Width);
        int height = Math.Max(1, context.PixelHeight > 0 ? context.PixelHeight
            : context.Height > 0 ? context.Height : frame.Height);
        long viewId = RenderViewIds.ScreenUi;
        _activeDraws.Clear();

        // Default is a transparent overlay over the 3D scene. A tool that owns
        // the whole screen (the editor) registers an opaque backdrop so the UI
        // target itself carries the graphite surface.
        var backdrop = V12.Core.GameRoot.Instance?.Registry.Get<V12.Core.UI.Paper.IUiBackdrop>();
        var uiClear = backdrop is { Enabled: true }
            ? new Vector4(backdrop.Color.X, backdrop.Color.Y, backdrop.Color.Z, 1f)
            : new Vector4(0f, 0f, 0f, 0f);

        string shapeUri = string.IsNullOrWhiteSpace(frame.ShapeShaderUri)
            ? "shader://v12.paper/paper"
            : frame.ShapeShaderUri;
        string textUri = string.IsNullOrWhiteSpace(frame.TextShaderUri)
            ? "shader://v12.paper/text"
            : frame.TextShaderUri;
        bool shapeOk = ShaderAssetRegistry.Instance.TryResolve(shapeUri, out _, out long shapeVersion);
        bool textOk = ShaderAssetRegistry.Instance.TryResolve(textUri, out _, out long textVersion);

        if (shapeOk && textOk
            && _memoValid
            && ReferenceEquals(frame, _memoFrame)
            && width == _memoWidth && height == _memoHeight
            && Equals(target, _memoTarget)
            && uiClear == _memoClear
            && shapeVersion == _memoShapeVersion && textVersion == _memoTextVersion)
        {
            builder.Views.Add(_memoView);
            foreach (var item in _memoItems)
            {
                _resources.TouchMesh(item.Mesh);
                _resources.TouchMaterial(item.Material);
                builder.Items.Add(item);
            }
            return;
        }

        // No camera: the ortho matrices carry placement. Drawn last so it
        // composites over every scene view.
        var view = new RenderView
        {
            Id = viewId,
            ViewportId = 0,
            WorldId = Guid.Empty,
            CameraElementId = 0,
            IsCurrentCamera = false,
            View = Matrix4x4.CreateTranslation(0f, 0f, -1f),
            Projection = Matrix4x4.CreateOrthographic(width, height, 0.1f, 10f),
            ProjectionMetadata = new ProjectionMetadata(
                ProjectionKind.Orthographic,
                0.1f,
                10f,
                0f,
                height),
            Viewport = new ViewportRect(0f, 0f, width, height),
            Clear = new ClearSettings(ClearMode.Color, uiClear),
            Target = target,
            LayerMask = RenderLayers.Ui,
            Eye = StereoEye.None,
            Priority = int.MaxValue,
        };
        builder.Views.Add(view);

        if (frame.Meshes.Count == 0)
        {
            RemoveStale(viewId, _activeDraws);
            StoreMemo(frame, width, height, target, uiClear, shapeVersion, textVersion, view, builder.Items.Count, builder);
            return;
        }

        int itemStart = builder.Items.Count;

        for (int i = 0; i < frame.Meshes.Count; i++)
        {
            var mesh = frame.Meshes[i];
            if (mesh.Indices.Length < 3 || mesh.Positions.Length == 0)
                continue;

            string uri = mesh.IsText ? textUri : shapeUri;
            if (!ShaderAssetRegistry.Instance.TryResolve(uri, out var program, out long shaderVersion))
                continue;

            var shader = _resources.GetOrCreateShader("shader:" + uri, program, shaderVersion);
            var uiMesh = BuildOrReuseMesh(mesh, width, height, viewId, i);
            if (uiMesh is null)
                continue;

            int materialHash = ComputeMaterialHash(mesh, frame, uri, shaderVersion);
            var materialKey = (viewId, i, uri);
            if (!_materialCache.TryGetValue(materialKey, out var materialState) ||
                materialState.Hash != materialHash ||
                !_resources.IsMaterialValid(materialState.Handle))
            {
                var parameters = BuildParameters(mesh, frame, program.Reflection);
                var textures = BuildTextures(mesh, program.Reflection);

                var desc = new MaterialDesc(
                    Blend: BlendMode.Alpha,
                    Cull: CullMode.None,
                    DepthTest: false,
                    DepthWrite: false,
                    Lit: false,
                    CastShadows: false,
                    ReceiveShadows: false,
                    Parameters: parameters,
                    Textures: textures);

                var material = _resources.GetOrCreateMaterial(
                    $"ui-mat:{viewId}:{i}:{uri}",
                    shader,
                    desc,
                    materialHash);

                materialState = new UiMaterialState
                {
                    Hash = materialHash,
                    Handle = material,
                };
                _materialCache[materialKey] = materialState;
            }
            else
            {
                // The draw builder holds the handle across frames, so keep the
                // resource cache aware of it without rebuilding the descriptor.
                _resources.TouchMaterial(materialState.Handle);
            }

            _activeDraws.Add(i);
            builder.Items.Add(new DrawItem
            {
                ElementId = 0,
                WorldId = Guid.Empty,
                ViewId = viewId,
                Mesh = uiMesh.Value,
                Material = materialState.Handle,
                World = Matrix4x4.Identity,
                Clip = ClipRect.None,
                SortKey = (uint)i,
                LayerMask = RenderLayers.Ui,
                Active = true,
                OverridesIndex = -1,
            });
        }

        RemoveStale(viewId, _activeDraws);
        StoreMemo(frame, width, height, target, uiClear, shapeVersion, textVersion, view, itemStart, builder);
    }

    private void StoreMemo(
        PaperFrame frame,
        int width,
        int height,
        RenderTargetHandle? target,
        Vector4 clear,
        long shapeVersion,
        long textVersion,
        RenderView view,
        int itemStart,
        RenderFrameBuilder builder)
    {
        _memoFrame = frame;
        _memoWidth = width;
        _memoHeight = height;
        _memoTarget = target;
        _memoClear = clear;
        _memoShapeVersion = shapeVersion;
        _memoTextVersion = textVersion;
        _memoView = view;
        _memoItems.Clear();
        if (builder.Items.Count > itemStart)
            _memoItems.AddRange(builder.Items.GetRange(itemStart, builder.Items.Count - itemStart));
        _memoValid = true;
    }

    /// <summary>
    /// Emits a world-space canvas as ordinary scene meshes. Vertices stay in
    /// canvas pixel space so Paper's brush and scissor uniforms keep working
    /// unchanged; the draw matrix scales them to metres and applies the canvas
    /// placement. No view and no render target is created.
    /// </summary>
    public void AppendWorld(
        long canvasId,
        PaperFrame frame,
        in WorldCanvasSnapshot canvas,
        uint sortBase,
        RenderFrameBuilder builder)
    {
        long viewId = canvasId;
        _activeDraws.Clear();

        if (frame.Meshes.Count == 0)
        {
            RemoveStale(viewId, _activeDraws);
            return;
        }

        int width = Math.Max(1, canvas.PixelWidth);
        int height = Math.Max(1, canvas.PixelHeight);

        // Pixel space -> canvas metres -> element placement (row-vector order).
        float metresPerPixelX = canvas.WidthMetres / width;
        float metresPerPixelY = canvas.HeightMetres / height;
        var canvasToWorld = Matrix4x4.CreateScale(
            metresPerPixelX,
            metresPerPixelY,
            MathF.Min(metresPerPixelX, metresPerPixelY)) * canvas.World;

        // The shader reconstructs canvas pixels from vertex positions; make sure
        // it has the surface size even if the frame was captured without one.
        var shaderFrame = frame.Width > 0 && frame.Height > 0
            ? frame
            : new PaperFrame
            {
                Width = width,
                Height = height,
                ShapeShaderUri = frame.ShapeShaderUri,
                TextShaderUri = frame.TextShaderUri,
            };

        // World canvases use their own spatial shader pair. The mesh vertices are
        // still canvas pixels, but the world model matrix is between them and the
        // shader, so this variant recovers pixels through the inverse model
        // matrix before sampling brushes, scissors and the font atlas.
        //
        // A canvas may opt into the flat HUD shader: it keeps the font SDF but
        // drops the pixel-space brush/scissor masks, which is what a small wrist
        // or HUD panel wants when it is viewed at steep angles.
        bool flat = string.Equals(canvas.WorldShader, "flat", StringComparison.OrdinalIgnoreCase);
        string shapeUri = flat ? "shader://v12.paper/world-flat" : "shader://v12.paper/world";
        string textUri = flat ? "shader://v12.paper/world-flat" : "shader://v12.paper/world-text";

        for (int i = 0; i < frame.Meshes.Count; i++)
        {
            var mesh = frame.Meshes[i];
            if (mesh.Indices.Length < 3 || mesh.Positions.Length == 0)
                continue;

            string uri = mesh.IsText ? textUri : shapeUri;
            if (!ShaderAssetRegistry.Instance.TryResolve(uri, out var program, out long shaderVersion))
                continue;

            var shader = _resources.GetOrCreateShader("shader:" + uri, program, shaderVersion);
            var uiMesh = BuildOrReuseMesh(mesh, width, height, viewId, i);
            if (uiMesh is null)
                continue;

            int materialHash = ComputeMaterialHash(mesh, shaderFrame, uri, shaderVersion);
            var materialKey = (viewId, i, uri);
            if (!_materialCache.TryGetValue(materialKey, out var materialState) ||
                materialState.Hash != materialHash ||
                !_resources.IsMaterialValid(materialState.Handle))
            {
                var parameters = BuildParameters(mesh, shaderFrame, program.Reflection);
                var textures = BuildTextures(mesh, program.Reflection);

                var desc = new MaterialDesc(
                    Blend: BlendMode.Alpha,
                    Cull: CullMode.None,
                    // Depth-test against the scene so a wall in front hides the
                    // canvas, but never write depth: UI layers are painter ordered.
                    DepthTest: true,
                    DepthWrite: false,
                    Lit: false,
                    CastShadows: false,
                    ReceiveShadows: false,
                    Parameters: parameters,
                    Textures: textures);

                var material = _resources.GetOrCreateMaterial(
                    $"ui-mat:w{viewId}:{i}:{uri}",
                    shader,
                    desc,
                    materialHash);

                materialState = new UiMaterialState
                {
                    Hash = materialHash,
                    Handle = material,
                };
                _materialCache[materialKey] = materialState;
            }
            else
            {
                _resources.TouchMaterial(materialState.Handle);
            }

            _activeDraws.Add(i);
            builder.Items.Add(new DrawItem
            {
                ElementId = canvas.ElementId,
                WorldId = canvas.WorldId,
                // Scene item: renders in every view whose world/layer matches.
                ViewId = 0,
                Mesh = uiMesh.Value,
                Material = materialState.Handle,
                World = canvasToWorld,
                Clip = ClipRect.None,
                SortKey = sortBase + (uint)i,
                LayerMask = RenderLayers.Default,
                Active = true,
                OverridesIndex = -1,
            });
        }

        RemoveStale(viewId, _activeDraws);
    }

    private MeshHandle? BuildOrReuseMesh(
        PaperMesh mesh,
        int width,
        int height,
        long viewId,
        int drawIndex)
    {
        int hash = ComputeMeshHash(mesh, width, height, drawIndex);
        var key = (viewId, drawIndex);

        if (_meshCache.TryGetValue(key, out var state) &&
            state.Hash == hash &&
            _resources.IsMeshValid(state.Handle))
        {
            _resources.TouchMesh(state.Handle);
            return state.Handle;
        }

        var handle = BuildMesh(mesh, width, height, hash, drawIndex, viewId);
        if (handle is null)
        {
            _meshCache.Remove(key);
            return null;
        }

        _meshCache[key] = new UiMeshState
        {
            Hash = hash,
            Handle = handle.Value,
        };
        return handle;
    }

    /// <summary>
    /// Hashes only the vertices the draw call actually references. The Paper
    /// capture shares one vertex buffer across every draw call, so hashing the
    /// whole buffer per batch would multiply the work. A stable hash lets a
    /// static HUD reuse its GPU mesh instead of rebuilding and re-uploading it
    /// every frame.
    /// </summary>
    private static int ComputeMeshHash(PaperMesh mesh, int width, int height, int drawIndex)
    {
        var hash = new HashCode();
        hash.Add(width);
        hash.Add(height);
        hash.Add(drawIndex);

        var indices = mesh.Indices;
        for (int i = 0; i < indices.Length; i++)
        {
            uint raw = indices[i];
            hash.Add(raw);

            int vertex = (int)raw;
            if (vertex < 0 || vertex >= mesh.Positions.Length)
                continue;

            hash.Add(mesh.Positions[vertex]);
            if (vertex < mesh.UVs.Length)
                hash.Add(mesh.UVs[vertex]);
            if (vertex < mesh.Colors.Length)
                hash.Add(mesh.Colors[vertex]);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// Hashes every CPU-side value that feeds a UI material. Two frames that
    /// produce the same batch reuse the same material instead of rebuilding its
    /// parameter array, texture bindings and descriptor.
    /// </summary>
    private static int ComputeMaterialHash(
        PaperMesh mesh,
        PaperFrame frame,
        string uri,
        long shaderVersion)
    {
        var hash = new HashCode();
        hash.Add(uri);
        hash.Add(shaderVersion);
        hash.Add(mesh.IsText);
        hash.Add(mesh.Texture);
        hash.Add(mesh.FontAtlas);
        hash.Add(mesh.TextureId);
        hash.Add(mesh.FontAtlasId);
        hash.Add(mesh.TextureVersion);
        hash.Add(mesh.FontAtlasVersion);
        hash.Add(frame.Width);
        hash.Add(frame.Height);

        hash.Add(mesh.Brush.Type);
        hash.Add(mesh.Brush.Color1);
        hash.Add(mesh.Brush.Color2);
        hash.Add(mesh.Brush.Point1);
        hash.Add(mesh.Brush.Point2);
        hash.Add(mesh.Brush.CornerRadii);
        hash.Add(mesh.Brush.Feather);

        hash.Add(mesh.ScissorTransform);
        hash.Add(mesh.ScissorTranslation);
        hash.Add(mesh.ScissorExt);
        hash.Add(mesh.BrushTransform);
        hash.Add(mesh.BrushTranslation);
        hash.Add(mesh.TextureTransform);
        hash.Add(mesh.TextureTranslation);
        hash.Add(mesh.AtlasTexelSize);
        hash.Add(mesh.SdfPxRange);

        return hash.ToHashCode();
    }

    private void RemoveStale(long viewId, HashSet<int> active)
    {
        _removeDraws.Clear();
        foreach (var key in _meshCache.Keys)
        {
            if (key.ViewId == viewId && !active.Contains(key.DrawIndex))
                _removeDraws.Add(key.DrawIndex);
        }
        foreach (int index in _removeDraws)
            _meshCache.Remove((viewId, index));

        _removeMaterials.Clear();
        foreach (var key in _materialCache.Keys)
        {
            if (key.ViewId == viewId && !active.Contains(key.DrawIndex))
                _removeMaterials.Add(key);
        }
        foreach (var key in _removeMaterials)
            _materialCache.Remove(key);
    }

    private MeshHandle? BuildMesh(
        PaperMesh mesh,
        int width,
        int height,
        long version,
        int drawIndex,
        long viewId)
    {
        int sourceVertices = mesh.Positions.Length;
        var remap = new Dictionary<int, int>(Math.Min(sourceVertices, mesh.Indices.Length));
        var positions = new List<Vector3>(mesh.Indices.Length);
        var uvs = new List<Vector2>(mesh.Indices.Length);
        var colors = new List<Vector4>(mesh.Indices.Length);
        var indices = new List<uint>(mesh.Indices.Length);
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float z = 0.0005f * drawIndex;

        foreach (uint raw in mesh.Indices)
        {
            if (raw >= sourceVertices)
                continue;

            int g = (int)raw;
            if (!remap.TryGetValue(g, out int local))
            {
                local = positions.Count;
                remap[g] = local;

                var p = mesh.Positions[g];
                positions.Add(new Vector3(p.X - halfW, halfH - p.Y, z));

                uvs.Add(g < mesh.UVs.Length ? mesh.UVs[g] : Vector2.Zero);

                if (g < mesh.Colors.Length)
                {
                    colors.Add(mesh.Colors[g]);
                }
                else
                {
                    colors.Add(Vector4.One);
                }
            }

            indices.Add((uint)local);
        }

        if (indices.Count < 3 || positions.Count == 0)
            return null;

        var normals = new Vector3[positions.Count];
        Array.Fill(normals, Vector3.UnitZ);

        var data = MeshDataFactory.CreatePositionNormalUv0Color(
            positions.ToArray(),
            normals,
            uvs.ToArray(),
            colors.ToArray(),
            indices.ToArray());

        return _resources.GetOrCreateMesh(
            $"ui-mesh:{viewId}:{drawIndex}:{mesh.TextureId}:{mesh.FontAtlasId}:{mesh.IndexOffset}",
            data,
            version);
    }

    private MaterialValue[] BuildParameters(
        PaperMesh mesh,
        PaperFrame frame,
        ShaderReflection? reflection)
    {
        if (reflection is null || reflection.Parameters.Count == 0)
            return Array.Empty<MaterialValue>();

        int maxIndex = -1;
        foreach (var parameter in reflection.Parameters)
            maxIndex = Math.Max(maxIndex, parameter.Index);

        if (maxIndex < 0)
            return Array.Empty<MaterialValue>();

        var values = new MaterialValue[maxIndex + 1];
        foreach (var parameter in reflection.Parameters)
        {
            values[parameter.Index] = ValueFor(parameter.Name, mesh, frame);
        }

        return values;
    }

    private static MaterialValue ValueFor(string name, PaperMesh mesh, PaperFrame frame)
    {
        return name switch
        {
            "scissorTransform" => MaterialValue.From(mesh.ScissorTransform),
            "scissorTranslation" => MaterialValue.From(mesh.ScissorTranslation),
            "scissorExt" => MaterialValue.From(mesh.ScissorExt),
            "brushTransform" => MaterialValue.From(mesh.BrushTransform),
            "brushTranslation" => MaterialValue.From(mesh.BrushTranslation),
            "brushType" => MaterialValue.From(mesh.Brush.Type),
            "brushColor1" => MaterialValue.From(mesh.Brush.Color1),
            "brushColor2" => MaterialValue.From(mesh.Brush.Color2),
            "brushParams" => MaterialValue.From(new Vector4(
                mesh.Brush.Point1.X,
                mesh.Brush.Point1.Y,
                mesh.Brush.Point2.X,
                mesh.Brush.Point2.Y)),
            "brushParams2" => MaterialValue.From(new Vector2(
                mesh.Brush.CornerRadii,
                mesh.Brush.Feather)),
            "textureTransform" => MaterialValue.From(mesh.TextureTransform),
            "textureTranslation" => MaterialValue.From(mesh.TextureTranslation),
            "atlasTexelSize" => MaterialValue.From(mesh.AtlasTexelSize),
            "sdfPxRange" => MaterialValue.From(mesh.SdfPxRange),
            "canvasSize" => MaterialValue.From(new Vector2(
                frame.Width > 0 ? frame.Width : 1,
                frame.Height > 0 ? frame.Height : 1)),
            _ => default,
        };
    }

    private MaterialTextureBinding[] BuildTextures(PaperMesh mesh, ShaderReflection? reflection)
    {
        var bindings = new List<MaterialTextureBinding>(2);

        TextureHandle texture;
        if (mesh.Texture is PaperTextureRef viewRef &&
            ViewTextureProvider?.Invoke(viewRef.ViewId) is { } viewTexture)
        {
            texture = viewTexture;
        }
        else if (mesh.TextureData is null)
        {
            texture = GetWhiteTexture();
        }
        else
        {
            texture = _resources.GetOrCreateTexture(
                "ui-tex:" + TextureKey(mesh.Texture, mesh.TextureId),
                mesh.TextureData,
                mesh.TextureVersion);
        }

        var font = mesh.FontAtlasData is null
            ? GetWhiteTexture()
            : _resources.GetOrCreateTexture(
                "ui-font:" + TextureKey(mesh.FontAtlas, mesh.FontAtlasId),
                mesh.FontAtlasData,
                mesh.FontAtlasVersion);

        if (reflection is null || reflection.Textures.Count == 0)
        {
            bindings.Add(new MaterialTextureBinding(0, texture));
            if (mesh.IsText)
                bindings.Add(new MaterialTextureBinding(1, font));
            return bindings.ToArray();
        }

        foreach (var slot in reflection.Textures)
        {
            var handle = slot.Name switch
            {
                "fontTex" => font,
                "tex0" => texture,
                _ => texture,
            };
            bindings.Add(new MaterialTextureBinding(slot.Slot, handle));
        }

        return bindings.ToArray();
    }

    private TextureHandle GetWhiteTexture()
    {
        // Asked of the cache every time on purpose: the entry may have been
        // retired, and a retained handle would fail validation downstream.
        return _resources.GetOrCreateTexture("ui-white", WhiteTextureData, 0);
    }

    private static string TextureKey(object? texture, string id) =>
        !string.IsNullOrEmpty(id)
            ? id
            : texture is null
                ? "null"
                : RuntimeHelpers.GetHashCode(texture).ToString();

}
