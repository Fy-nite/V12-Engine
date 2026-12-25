using Assimp;
using System;
using System.Numerics;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;

namespace V12.Components.Renderables
{
    /// <summary>
    /// A mesh built from raw arrays, or — when it was imported from a model —
    /// from <see cref="SourcePath"/> plus <see cref="PartIndex"/>. The arrays are
    /// runtime data and are not saved; the source reference is what persists, so
    /// a reloaded world rebuilds the geometry from the model file.
    ///
    /// <see cref="ModelImporter"/> puts one on each imported static part.
    /// </summary>
    [ComponentEntry("RENDER", "Static Mesh", SingleInstance = true, SortOrder = 5, Icon = "mesh")]
    public class StaticMesh : ComponentBase, IMeshRenderable
    {
        private double[] _points = Array.Empty<double>();
        private double[]? _uvs;
        private double[]? _normals;
        private double[]? _tangents;
        private uint[] _indices = Array.Empty<uint>();
        private bool _loaded;

        private string? _sourcePath;
        private int _partIndex = -1;

        /// <summary>Model file the part came from (<c>v12://</c>, <c>res://</c>
        /// or a plain path), or null for a hand-built mesh.</summary>
        public string? SourcePath
        {
            get => _sourcePath;
            set
            {
                if (string.Equals(_sourcePath, value, StringComparison.Ordinal))
                    return;
                _sourcePath = value;
                _loaded = false;
                _points = Array.Empty<double>();
                _uvs = null;
                _normals = null;
                _tangents = null;
                _indices = Array.Empty<uint>();
                MarkDirty();
            }
        }

        /// <summary>Index into <see cref="ModelLoader"/>'s flat part list for
        /// <see cref="SourcePath"/>.</summary>
        public int PartIndex
        {
            get => _partIndex;
            set
            {
                if (_partIndex == value)
                    return;
                _partIndex = value;
                _loaded = false;
                _points = Array.Empty<double>();
                _uvs = null;
                _normals = null;
                _tangents = null;
                _indices = Array.Empty<uint>();
                MarkDirty();
            }
        }

        public double[] MeshPoints
        {
            get { EnsureLoaded(); return _points; }
            set { _points = value ?? Array.Empty<double>(); _loaded = true; }
        }

        public double[]? MeshUvs
        {
            get { EnsureLoaded(); return _uvs; }
            set { _uvs = value; _loaded = true; }
        }

        public double[]? MeshNormals
        {
            get { EnsureLoaded(); return _normals; }
            set { _normals = value; _loaded = true; }
        }

        public double[]? MeshTangents
        {
            get { EnsureLoaded(); return _tangents; }
            set { _tangents = value; _loaded = true; }
        }

        public uint[] Indices
        {
            get { EnsureLoaded(); return _indices; }
            set { _indices = value ?? Array.Empty<uint>(); _loaded = true; }
        }

        public RenderType RenderType => RenderType.Mesh;

        public Material Material { get; set; } = new Material();

        public bool IsWorldLocked => true;

        /// <summary>Meshes carry no transform of their own: the node's placement
        /// lives on the element this component is attached to.</summary>
        public TRS LocalTransform => default;

        public Matrix4x4 WorldTransform => Owner?.WorldTransform ?? Matrix4x4.Identity;

        public StaticMesh() { }

        public StaticMesh(double[] points, uint[] indices)
        {
            _points = points ?? Array.Empty<double>();
            _indices = indices ?? Array.Empty<uint>();
            _loaded = true;
        }

        private void EnsureLoaded()
        {
            if (_loaded || _partIndex < 0 || string.IsNullOrWhiteSpace(_sourcePath))
                return;

            _loaded = true;
            try
            {
                var part = ModelLoader.GetPart(_sourcePath!, _partIndex);
                if (part is null)
                {
                    GameRoot.Log?.Warning(
                        "[StaticMesh] '{Asset}' has no part {Index}", _sourcePath, _partIndex);
                    return;
                }

                _points = part.Points;
                _uvs = part.Uvs;
                _normals = part.Normals;
                _tangents = part.Tangents;
                _indices = part.Indices;
            }
            catch (Exception ex)
            {
                GameRoot.Log?.Error(ex,
                    "[StaticMesh] Could not load part {Index} of '{Asset}'", _partIndex, _sourcePath);
            }
        }

        /// <summary>Read-only geometry summary. The raw arrays are deliberately
        /// not exposed as editable rows; an imported part is derived data.</summary>
        public override void BuildInspector(V12.Core.UI.IInspector inspector)
        {
            inspector.Section("Geometry");
            if (!string.IsNullOrWhiteSpace(SourcePath))
            {
                inspector.ReadOnly("Source", SourcePath!);
                inspector.ReadOnly("Part", PartIndex);
            }
            inspector.ReadOnly("Vertices", MeshPoints.Length / 3);
            inspector.ReadOnly("Triangles", Indices.Length / 3);
            inspector.ReadOnly("UVs", MeshUvs is null ? "none (projected)" : "UV0");
            inspector.ReadOnly("Normals", MeshNormals is null ? "derived from winding" : "authored");
            inspector.ReadOnly("Tangents", MeshTangents is null ? "none" : "authored");
            MeshRendererSetup.AddInspectorButton(inspector, this);
        }

        public override string ToString() =>
            $"StaticMesh({MeshPoints.Length / 3} verts, {Indices.Length / 3} tris)";
    }
}
