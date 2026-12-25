using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using V12.Rendering;

namespace V12.Core.Rendering;

/// <summary>
/// Registry of V12 shader assets. Built-ins (for example the Paper UI shaders)
/// are registered by their owning library; mounted .v12shader files can be
/// registered from their manifest JSON. The renderer receives a plain
/// <see cref="ShaderProgram"/> with source and reflection.
/// </summary>
public sealed class ShaderAssetRegistry
{
    private sealed class Entry
    {
        public ShaderProgram Program;
        public long Version;
    }

    public static ShaderAssetRegistry Instance { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public void Register(string uri, in ShaderProgram program, long version = 1)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new ArgumentException("Shader URI cannot be empty.", nameof(uri));

        lock (_lock)
        {
            _entries[uri] = new Entry { Program = program, Version = version };
        }
    }

    /// <summary>
    /// Registers a manifest. The canonical manifest carries a top-level
    /// <c>glsl</c> path to a sibling <c>.glsl</c> file (so shader source keeps
    /// real file/LSP support instead of a JSON-escaped string); the caller
    /// that knows the manifest's location — <see cref="ShaderAssetLoader"/>
    /// for files and paks, the owning library for embedded resources —
    /// passes the resolved file text as <paramref name="resolvedGlslSource"/>.
    /// An inline legacy <c>backends</c> object still works as fallback.
    ///
    /// For canonical GLSL the reflection is derived from the source's uniform
    /// declarations (<see cref="GlslUniformScanner"/>); hand-written
    /// <c>parameters</c>/<c>textures</c> lists are still accepted but must
    /// match the derivation exactly. The registered version is a hash of the
    /// GLSL source, so editing the shader invalidates cached programs with
    /// no manual version bump. Legacy (Godot) sources keep their manifest
    /// reflection and version untouched.
    /// </summary>
    public void RegisterJson(string uri, string json, string? resolvedGlslSource = null)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new ArgumentException("Shader URI cannot be empty.", nameof(uri));
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("Shader manifest cannot be empty.", nameof(json));

        var manifest = JsonSerializer.Deserialize<Manifest>(json, JsonOptions)
                       ?? throw new InvalidDataException($"Shader manifest '{uri}' is empty or invalid.");

        var parameters = new List<ShaderParameter>(manifest.Parameters.Count);
        foreach (var p in manifest.Parameters)
        {
            parameters.Add(new ShaderParameter(
                p.Name ?? string.Empty,
                p.Index,
                ParseKind(p.Kind)));
        }

        var textures = new List<ShaderTextureSlot>(manifest.Textures.Count);
        foreach (var t in manifest.Textures)
            textures.Add(new ShaderTextureSlot(t.Name ?? string.Empty, t.Slot));

        string? source = null;
        ShaderSourceLanguage language = ShaderSourceLanguage.None;

        if (!string.IsNullOrWhiteSpace(manifest.Glsl))
        {
            if (!string.IsNullOrWhiteSpace(resolvedGlslSource))
            {
                source = resolvedGlslSource;
                language = ShaderSourceLanguage.Glsl;
            }
            else if (LooksLikeInlineSource(manifest.Glsl))
            {
                source = manifest.Glsl;
                language = ShaderSourceLanguage.Glsl;
            }
            else
            {
                throw new InvalidDataException(
                    $"Shader manifest '{uri}' references GLSL file '{manifest.Glsl}'; load it through ShaderAssetLoader or pass the resolved GLSL text so the file can be read.");
            }
        }
        else if (manifest.Backends is not null)
        {
            // Canonical authored GLSL wins on every backend: renderers that
            // consume it natively (Rockstar/R3D) use it verbatim and renderers
            // that do not (NovaV2/Godot) translate it in CreateShader. The
            // godot_* keys are legacy fallback for pre-GLSL manifests.
            if (!string.IsNullOrWhiteSpace(manifest.Backends.Glsl))
            {
                source = manifest.Backends.Glsl;
                language = ShaderSourceLanguage.Glsl;
            }
            else if (!string.IsNullOrWhiteSpace(manifest.Backends.GodotSpatial))
            {
                source = manifest.Backends.GodotSpatial;
                language = ShaderSourceLanguage.GodotSpatial;
            }
            else if (!string.IsNullOrWhiteSpace(manifest.Backends.GodotCanvasItem))
            {
                source = manifest.Backends.GodotCanvasItem;
                language = ShaderSourceLanguage.GodotCanvasItem;
            }
        }

        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidDataException($"Shader manifest '{uri}' has no supported backend source.");

        ShaderReflection reflection;
        long version;
        if (language == ShaderSourceLanguage.Glsl)
        {
            var scanned = GlslUniformScanner.Scan(source, uri);
            ValidateManifestReflection(uri, parameters, textures, scanned);
            reflection = new ShaderReflection(
                scanned.Parameters,
                scanned.Textures,
                Array.Empty<VertexAttribute>());
            version = HashVersion(source);
        }
        else
        {
            reflection = new ShaderReflection(
                parameters,
                textures,
                Array.Empty<VertexAttribute>());
            version = manifest.Version <= 0 ? 1 : manifest.Version;
        }

        var program = new ShaderProgram(
            BuiltIn: BuiltInShader.None,
            Reflection: reflection,
            AssetUri: uri,
            Source: source,
            SourceLanguage: language,
            Framing: ParseFraming(uri, manifest.Framing));

        Register(uri, program, version);
    }

    public bool TryResolve(string uri, out ShaderProgram program, out long version)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(uri, out var entry))
            {
                program = entry.Program;
                version = entry.Version;
                return true;
            }
        }

        program = default;
        version = 0;
        return false;
    }

    public ShaderProgram Resolve(string uri)
    {
        if (TryResolve(uri, out var program, out _))
            return program;
        throw new InvalidOperationException($"Shader asset '{uri}' is not registered.");
    }

    /// <summary>
    /// A non-empty hand-written reflection list must match the derivation
    /// from the GLSL exactly; drift between manifest and source fails loudly
    /// here instead of silently binding the wrong uniform at render time.
    /// </summary>
    private static void ValidateManifestReflection(
        string uri,
        List<ShaderParameter> manifestParameters,
        List<ShaderTextureSlot> manifestTextures,
        GlslUniformScanner.Result scanned)
    {
        if (manifestParameters.Count > 0)
        {
            if (manifestParameters.Count != scanned.Parameters.Count)
            {
                throw new InvalidDataException(
                    $"Shader manifest '{uri}' declares {manifestParameters.Count} parameter(s) but its GLSL declares {scanned.Parameters.Count}; remove the hand-written 'parameters' list and let reflection derive from the source.");
            }
            for (int i = 0; i < manifestParameters.Count; i++)
            {
                var declared = manifestParameters[i];
                var actual = scanned.Parameters[i];
                if (declared.Name != actual.Name || declared.Index != actual.Index || declared.Kind != actual.Kind)
                {
                    throw new InvalidDataException(
                        $"Shader manifest '{uri}' parameter {i} is '{declared.Name}' (index {declared.Index}, kind {declared.Kind}) but its GLSL declares '{actual.Name}' (index {actual.Index}, kind {actual.Kind}).");
                }
            }
        }

        if (manifestTextures.Count > 0)
        {
            if (manifestTextures.Count != scanned.Textures.Count)
            {
                throw new InvalidDataException(
                    $"Shader manifest '{uri}' declares {manifestTextures.Count} texture slot(s) but its GLSL declares {scanned.Textures.Count}; remove the hand-written 'textures' list and let reflection derive from the source.");
            }
            for (int i = 0; i < manifestTextures.Count; i++)
            {
                var declared = manifestTextures[i];
                var actual = scanned.Textures[i];
                if (declared.Name != actual.Name || declared.Slot != actual.Slot)
                {
                    throw new InvalidDataException(
                        $"Shader manifest '{uri}' texture slot {i} is '{declared.Name}' (slot {declared.Slot}) but its GLSL declares '{actual.Name}' (slot {actual.Slot}).");
                }
            }
        }
    }

    private static ShaderFraming? ParseFraming(string uri, FramingManifest? framing)
    {
        if (framing is null)
            return null;

        return new ShaderFraming(
            Blend: ParseFramingEnum<BlendMode>(uri, "blend", framing.Blend),
            Cull: ParseFramingEnum<CullMode>(uri, "cull", framing.Cull),
            DepthTest: framing.DepthTest ?? true,
            DepthWrite: framing.DepthWrite ?? true,
            Lit: framing.Lit ?? true);
    }

    private static T ParseFramingEnum<T>(string uri, string field, string? value)
        where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
            return default;
        if (Enum.TryParse<T>(value, ignoreCase: true, out var parsed))
            return parsed;
        throw new InvalidDataException(
            $"Shader manifest '{uri}' framing '{field}' value '{value}' is not a known {typeof(T).Name}.");
    }

    /// <summary>Stable content-derived version: editing the GLSL source is the bump.</summary>
    internal static long HashVersion(string source)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        long version = BitConverter.ToInt64(hash, 0);
        return version == 0 ? 1 : version;
    }

    /// <summary>True when a <c>glsl</c> value is inline source rather than a file path.</summary>
    internal static bool LooksLikeInlineSource(string value)
        => value.Contains('\n') || value.Contains("void ", StringComparison.Ordinal);

    private static MaterialValueKind ParseKind(string? kind)
    {
        return Enum.TryParse<MaterialValueKind>(kind, true, out var value)
            ? value
            : MaterialValueKind.Float;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class Manifest
    {
        public string? Name { get; set; }
        public int Version { get; set; } = 1;

        /// <summary>Path (relative to the manifest) of the canonical GLSL source file.</summary>
        public string? Glsl { get; set; }
        public List<ParameterManifest> Parameters { get; set; } = new();
        public List<TextureManifest> Textures { get; set; } = new();
        public FramingManifest? Framing { get; set; }
        public BackendManifest? Backends { get; set; }
    }

    private sealed class ParameterManifest
    {
        public string? Name { get; set; }
        public int Index { get; set; }
        public string? Kind { get; set; }
    }

    private sealed class TextureManifest
    {
        public string? Name { get; set; }
        public int Slot { get; set; }
    }

    private sealed class FramingManifest
    {
        public string? Blend { get; set; }
        public string? Cull { get; set; }
        public bool? DepthTest { get; set; }
        public bool? DepthWrite { get; set; }
        public bool? Lit { get; set; }
    }

    private sealed class BackendManifest
    {
        [JsonPropertyName("glsl")]
        public string? Glsl { get; set; }

        [JsonPropertyName("godot_spatial")]
        public string? GodotSpatial { get; set; }

        [JsonPropertyName("godot_canvas_item")]
        public string? GodotCanvasItem { get; set; }
    }
}
