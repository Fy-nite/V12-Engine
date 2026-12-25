using Assimp;
using System;
using System.Numerics;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;
using V12.Core.UI;

namespace V12.Components.Renderables
{
    /// <summary>
    /// Procedural UV sphere centred on the element origin. Pure geometry:
    /// dimensions live in the vertices, placement lives on the element.
    /// </summary>
    [ComponentEntry("RENDER", "Sphere Mesh", SingleInstance = true, SortOrder = 8, Icon = "globe")]
    public class SphereMesh : ComponentBase, IMeshRenderable
    {
        private float _radius = 0.5f;
        private int _stacks = 24;
        private int _slices = 32;

        private double[]? _meshPoints;
        private double[]? _uvs;
        private double[]? _normals;
        private uint[]? _indices;
        private Material? _material;

        public RenderType RenderType => RenderType.Mesh;

        public double[] MeshPoints => _meshPoints ??= GeneratePoints();

        public double[]? MeshUvs => _uvs ??= GenerateUvs();

        public double[]? MeshNormals => _normals ??= GenerateNormals();

        public uint[] Indices => _indices ??= GenerateIndices();

        public Material Material => _material ??= new Material();

        public bool IsWorldLocked => true;

        public TRS LocalTransform => default;

        public Matrix4x4 WorldTransform => Owner?.WorldTransform ?? Matrix4x4.Identity;

        public SphereMesh() { }

        public SphereMesh(string name)
        {
            Name = name;
        }

        /// <summary>Sphere radius in metres.</summary>
        public float Radius
        {
            get => _radius;
            set
            {
                float next = MathF.Max(1e-4f, value);
                if (next == _radius) return;
                _radius = next;
                InvalidateMesh();
            }
        }

        /// <summary>Latitude rings from pole to pole (higher = smoother silhouette).</summary>
        public int Stacks
        {
            get => _stacks;
            set
            {
                int next = Math.Max(2, value);
                if (next == _stacks) return;
                _stacks = next;
                InvalidateMesh();
            }
        }

        /// <summary>Longitude segments around the axis (higher = rounder equator).</summary>
        public int Slices
        {
            get => _slices;
            set
            {
                int next = Math.Max(3, value);
                if (next == _slices) return;
                _slices = next;
                InvalidateMesh();
            }
        }

        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Sphere Mesh");
            inspector.Float("Radius", () => Radius, v => Radius = v);
            inspector.Int("Stacks", () => Stacks, v => Stacks = v);
            inspector.Int("Slices", () => Slices, v => Slices = v);
            inspector.ReadOnly("Vertices", MeshPoints.Length / 3);
            inspector.ReadOnly("Triangles", Indices.Length / 3);
            MeshRendererSetup.AddInspectorButton(inspector, this);
        }

        private void InvalidateMesh()
        {
            _meshPoints = null;
            _uvs = null;
            _normals = null;
            _indices = null;
            MarkDirty();
        }

        private double[] GeneratePoints()
        {
            int stacks = _stacks;
            int slices = _slices;
            var points = new double[(stacks + 1) * (slices + 1) * 3];
            int k = 0;
            for (int i = 0; i <= stacks; i++)
            {
                double phi = Math.PI * i / stacks;
                double sinPhi = Math.Sin(phi);
                double cosPhi = Math.Cos(phi);
                for (int j = 0; j <= slices; j++)
                {
                    double theta = 2.0 * Math.PI * j / slices;
                    points[k++] = _radius * sinPhi * Math.Cos(theta);
                    points[k++] = _radius * cosPhi;
                    points[k++] = _radius * sinPhi * Math.Sin(theta);
                }
            }
            return points;
        }

        private double[] GenerateNormals()
        {
            int stacks = _stacks;
            int slices = _slices;
            var normals = new double[(stacks + 1) * (slices + 1) * 3];
            int k = 0;
            for (int i = 0; i <= stacks; i++)
            {
                double phi = Math.PI * i / stacks;
                double sinPhi = Math.Sin(phi);
                double cosPhi = Math.Cos(phi);
                for (int j = 0; j <= slices; j++)
                {
                    double theta = 2.0 * Math.PI * j / slices;
                    normals[k++] = sinPhi * Math.Cos(theta);
                    normals[k++] = cosPhi;
                    normals[k++] = sinPhi * Math.Sin(theta);
                }
            }
            return normals;
        }

        private double[] GenerateUvs()
        {
            int stacks = _stacks;
            int slices = _slices;
            var uvs = new double[(stacks + 1) * (slices + 1) * 2];
            int k = 0;
            for (int i = 0; i <= stacks; i++)
            {
                double v = (double)i / stacks;
                for (int j = 0; j <= slices; j++)
                {
                    uvs[k++] = (double)j / slices;
                    uvs[k++] = v;
                }
            }
            return uvs;
        }

        private uint[] GenerateIndices()
        {
            int stacks = _stacks;
            int slices = _slices;
            int stride = slices + 1;
            var indices = new System.Collections.Generic.List<uint>((stacks - 1) * slices * 6);
            // Winding is CCW-outward (Godot backface-culls; MonoGame is CullNone).
            // Pole rows emit one non-degenerate triangle per quad; the other
            // rows emit both.
            for (int i = 0; i < stacks; i++)
            {
                bool topPoleRow = i == 0;
                bool bottomPoleRow = i == stacks - 1;
                for (int j = 0; j < slices; j++)
                {
                    uint a = (uint)(i * stride + j);
                    uint d = a + 1;
                    uint b = (uint)((i + 1) * stride + j);
                    uint c = b + 1;

                    if (!topPoleRow)
                    {
                        indices.Add(a);
                        indices.Add(d);
                        indices.Add(b);
                    }
                    if (!bottomPoleRow)
                    {
                        indices.Add(d);
                        indices.Add(c);
                        indices.Add(b);
                    }
                }
            }
            return indices.ToArray();
        }

        public override IWorldElement BuildUI() => new Element();
    }
}
