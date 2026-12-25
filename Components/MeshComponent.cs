using Assimp;
using System;
using System.Numerics;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;
using V12.Core.Networking;
using V12.Core.NetworkCable;
using V12.Core.UI;
using MongoDB.Bson.Serialization.Attributes;

namespace V12.Components
{
    /// <summary>Defines what primitive shape an element's mesh should use.</summary>
    public enum MeshShape
    {
        Box,
        Sphere,
        Capsule,
        Cylinder,
        Plane,
        Custom
    }

    /// <summary>
    /// Controls the rendered shape of an element.
    /// Width / Height / Depth map to the three axes of the primitive.
    /// For Sphere and Capsule they are diameters (radius = Width/2); the
    /// capsule's total height is Height, caps are spherical.
    /// </summary>
    [ComponentEntry("RENDER", "Mesh", SingleInstance = true, SortOrder = 1, Icon = "cube")]
    public class MeshComponent : ComponentBase, IMeshRenderable
    {
        private MeshShape _shape  = MeshShape.Box;
        private float     _width  = 1f;
        private float     _height = 1f;
        private float     _depth  = 1f;

        // Cached mesh data
        private double[] _meshPoints;
        private double[]? _uvs;
        private uint[] _indices;

        // Optional custom vertex/index data (used when Shape == Custom)
        private double[] _customMeshPoints;
        private uint[] _customIndices;
        public double[] CustomMeshPoints
        {
            get => _customMeshPoints;
            set { _customMeshPoints = value; InvalidateCache(); MarkDirty(); PublishMeshToSyncAuthoritative(); }
        }
        public uint[] CustomIndices
        {
            get => _customIndices;
            set { _customIndices = value; InvalidateCache(); MarkDirty(); PublishMeshToSyncAuthoritative(); }
        }

        // ── SyncValue-based network sync for mesh data ───────────────────────
        // These SyncValues are registered in SyncRegistry and synced via the
        // SyncManager path (separate from DirtyTracker's component-level BSON sync).
        // They provide fine-grained value-level sync for mesh vertex/index data.
        /// <summary>SyncValue wrapper for <see cref="MeshPoints"/> — syncs the computed/generated mesh vertex data.</summary>
        [Sync]
        public SyncValue<double[]>? MeshPointsValue { get; set; }

        /// <summary>SyncValue wrapper for <see cref="Indices"/> — syncs the computed/generated mesh index data.</summary>
        [Sync]
        public SyncValue<uint[]>? IndicesValue { get; set; }

        /// <summary>Sync key prefix, derived from element ID and component ID.</summary>
        private string Key => $"mesh/{Owner?.Id ?? 0}/{Id}";

		private string? _name = "Mesh";
		public override string? Name
		{
			get => _name;
			set
			{
				if (_name == value) return;
				_name = value;
				MarkDirty();
			}
		}
        public override string Description => "Primitive mesh shape";

        /// <summary>Generate editable mesh fields for the inspector.</summary>
        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Mesh");
            inspector.Enum("Shape", () => Shape, v => Shape = v);
            inspector.Float("Width", () => Width, v => Width = v);
            inspector.Float("Height", () => Height, v => Height = v);
            inspector.Float("Depth", () => Depth, v => Depth = v);
            V12.Components.Renderables.MeshRendererSetup.AddInspectorButton(inspector, this);
        }

        public MeshShape Shape
        {
            get => _shape;
            set { if (_shape != value) { _shape = value; InvalidateCache(); MarkDirty(); PublishMeshToSyncAuthoritative(); } }
        }

        public float Width
        {
            get => _width;
            set { if (Math.Abs(_width - value) > 0.0001f) { _width = value; InvalidateCache(); MarkDirty(); PublishMeshToSyncAuthoritative(); } }
        }

        public float Height
        {
            get => _height;
            set { if (Math.Abs(_height - value) > 0.0001f) { _height = value; InvalidateCache(); MarkDirty(); PublishMeshToSyncAuthoritative(); } }
        }

        public float Depth
        {
            get => _depth;
            set { if (Math.Abs(_depth - value) > 0.0001f) { _depth = value; InvalidateCache(); MarkDirty(); PublishMeshToSyncAuthoritative(); } }
        }

        public override void OnAttach(IWorldElement element)
        {
            base.OnAttach(element);
            var collider = element.GetComponent<ColliderComponent>();
            if (collider != null)
            {
                _width = collider.Width;
                _height = collider.Height;
                _depth = collider.Depth;
            }

            // Auto-create SyncValue<T> wrappers for [Sync]-marked properties
            SyncAutoCreator.EnsureSyncValues(this, Key);

            // Publish current mesh data into SyncValues (only on authoritative side;
            // the internal check in PublishMeshToSyncAuthoritative handles this safely).
            PublishMeshToSyncAuthoritative();
        }

        /// <summary>
        /// Publish the current mesh data into SyncValues so remote peers receive it.
        /// Call this explicitly on the authoritative instance (e.g. server) when mesh data changes.
        /// SyncValues are registered in SyncRegistry and synced via SyncManager batches,
        /// separate from the DirtyTracker's component-level BSON sync.
        /// On client (non-authoritative) instances this should NOT be called to avoid echo loops.
        /// </summary>
        public void PublishMeshToSyncAuthoritative()
        {
            // Only publish when on server or standalone (not a network client)
            var root = GameRoot.Instance;
            if (root == null) return;
            var host = root.Registry?.Get<NetworkHost>("NetworkHost");
            var client = root.Registry?.Get<NetworkClient>("NetworkClient");
            if (client != null && host == null) return; // pure client, don't push back

            if (MeshPoints != null)
            {
                if (MeshPointsValue == null)
                    MeshPointsValue = new SyncValue<double[]>($"{Key}/MeshPoints", MeshPoints, true);
                else
                    MeshPointsValue.Set(MeshPoints);
            }

            if (Indices != null)
            {
                if (IndicesValue == null)
                    IndicesValue = new SyncValue<uint[]>($"{Key}/Indices", Indices, true);
                else
                    IndicesValue.Set(Indices);
            }
        }

        public RenderType RenderType => RenderType.Mesh;

        public double[] MeshPoints => Shape == MeshShape.Custom && CustomMeshPoints != null ? CustomMeshPoints : (_meshPoints ??= GenerateMeshPoints());

        public uint[] Indices => Shape == MeshShape.Custom && CustomIndices != null ? CustomIndices : (_indices ??= GenerateIndices());

        public double[]? MeshUvs => Shape == MeshShape.Custom ? null : (_uvs ??= GenerateMeshUvs());

        public Material Material => null; // Use MaterialComponent from element

        public bool IsWorldLocked => true;

        [BsonIgnore]
        public TRS LocalTransform => throw new NotImplementedException();

        /// <summary>Fully composed world matrix: the element's world (meshes
        /// carry no transforms; dims live in the vertices).</summary>
        [BsonIgnore]
        public Matrix4x4 WorldTransform => Owner?.WorldTransform ?? Matrix4x4.Identity;

        public MeshComponent() { }
        public MeshComponent(MeshShape shape, float width = 1f, float height = 1f, float depth = 1f)
        {
            _shape  = shape;
            _width  = width;
            _height = height;
            _depth  = depth;
        }

        private void InvalidateCache()
        {
            _meshPoints = null;
            _uvs = null;
            _indices = null;
        }

        private double[] GenerateMeshPoints()
        {
            switch (Shape)
            {
                case MeshShape.Box:
                    return GenerateBoxPoints();
                case MeshShape.Plane:
                    return GeneratePlanePoints();
                case MeshShape.Sphere:
                    // StereoKit handles sphere generation better, but we provide points for generic renderers
                    return GenerateSpherePoints(16, 8);
                case MeshShape.Capsule:
                    return GenerateCapsulePoints(6, 16);
                case MeshShape.Cylinder:
                    return GenerateCylinderPoints(24);
                case MeshShape.Custom:
                    // Custom shape without vertex data — return empty so nothing renders
                    // rather than silently falling back to a box.
                    return Array.Empty<double>();
                default:
                    return GenerateBoxPoints();
            }
        }

        private uint[] GenerateIndices()
        {
            switch (Shape)
            {
                case MeshShape.Box:
                    return GenerateBoxIndices();
                case MeshShape.Plane:
                    return GeneratePlaneIndices();
                case MeshShape.Sphere:
                    return GenerateSphereIndices(16, 8);
                case MeshShape.Capsule:
                    return GenerateCapsuleIndices(6, 16);
                case MeshShape.Cylinder:
                    return GenerateCylinderIndices(24);
                case MeshShape.Custom:
                    // Custom shape without index data — return empty so nothing renders
                    // rather than silently falling back to box indices.
                    return Array.Empty<uint>();
                default:
                    return GenerateBoxIndices();
            }
        }

        private double[]? GenerateMeshUvs()
        {
            return Shape switch
            {
                MeshShape.Plane => new double[] { 0, 0, 1, 0, 1, 1, 0, 1 },
                MeshShape.Sphere => GenerateSphereUvs(16, 8),
                MeshShape.Capsule => GenerateCapsuleUvs(6, 16),
                // A cylinder has a side strip and two caps; let the renderer's
                // planar fallback unwrap it rather than hand it box UVs.
                MeshShape.Cylinder => null,
                _ => GenerateBoxUvs(),
            };
        }

        private static double[] GenerateBoxUvs()
        {
            var uvs = new double[24 * 2];
            for (int face = 0; face < 6; face++)
            {
                int i = face * 8;
                uvs[i + 0] = 0; uvs[i + 1] = 0;
                uvs[i + 2] = 1; uvs[i + 3] = 0;
                uvs[i + 4] = 1; uvs[i + 5] = 1;
                uvs[i + 6] = 0; uvs[i + 7] = 1;
            }
            return uvs;
        }

        private static double[] GenerateSphereUvs(int stacks, int slices)
        {
            var uvs = new System.Collections.Generic.List<double>((stacks + 1) * (slices + 1) * 2);
            for (int i = 0; i <= stacks; i++)
            {
                float v = (float)i / stacks;
                for (int j = 0; j <= slices; j++)
                {
                    uvs.Add((float)j / slices);
                    uvs.Add(v);
                }
            }
            return uvs.ToArray();
        }

        private static double[] GenerateCapsuleUvs(int capStacks, int slices)
        {
            int rows = (capStacks + 1) * 2;
            var uvs = new System.Collections.Generic.List<double>(rows * (slices + 1) * 2);
            for (int row = 0; row < rows; row++)
            {
                float v = rows <= 1 ? 0f : (float)row / (rows - 1);
                for (int j = 0; j <= slices; j++)
                {
                    uvs.Add((float)j / slices);
                    uvs.Add(v);
                }
            }
            return uvs.ToArray();
        }

        private double[] GenerateBoxPoints()
        {
            // Absolute dims: meshes carry no transforms, placement lives only
            // on the element, so dimensions bake into the vertices.
            float hx = _width * 0.5f, hy = _height * 0.5f, hz = _depth * 0.5f;
            return new double[] {
                -hx, -hy,  hz,  hx, -hy,  hz,  hx,  hy,  hz, -hx,  hy,  hz, // Front
                -hx, -hy, -hz, -hx,  hy, -hz,  hx,  hy, -hz,  hx, -hy, -hz, // Back
                -hx,  hy, -hz, -hx,  hy,  hz,  hx,  hy,  hz,  hx,  hy, -hz, // Top
                -hx, -hy, -hz,  hx, -hy, -hz,  hx, -hy,  hz, -hx, -hy,  hz, // Bottom
                 hx, -hy, -hz,  hx,  hy, -hz,  hx,  hy,  hz,  hx, -hy,  hz, // Right
                -hx, -hy, -hz, -hx, -hy,  hz, -hx,  hy,  hz, -hx,  hy, -hz  // Left
            };
        }

        private uint[] GenerateBoxIndices()
        {
            return new uint[] {
                0,1,2, 0,2,3, 4,5,6, 4,6,7, 8,9,10, 8,10,11,
                12,13,14, 12,14,15, 16,17,18, 16,18,19, 20,21,22, 20,22,23
            };
        }

        private double[] GeneratePlanePoints()
        {
            float hx = _width * 0.5f, hz = _depth * 0.5f;
            return new double[] {
                -hx, 0, -hz,
                 hx, 0, -hz,
                 hx, 0,  hz,
                -hx, 0,  hz
            };
        }

        private uint[] GeneratePlaneIndices()
        {
            return new uint[] { 0, 1, 2, 0, 2, 3 };
        }

        /// <summary>
        /// Y-aligned cylinder, matching the physics collider and
        /// <see cref="Renderables.CylinderMesh"/>. Width and depth are diameters;
        /// height is the full length.
        /// </summary>
        private double[] GenerateCylinderPoints(int slices)
        {
            float radius = MathF.Min(_width, _depth) * 0.5f;
            float h = _height * 0.5f;
            var points = new System.Collections.Generic.List<double>(slices * 4 * 3 + (slices + 1) * 6);

            for (int i = 0; i < slices; i++)
            {
                double a0 = 2 * Math.PI * i / slices;
                double a1 = 2 * Math.PI * (i + 1) / slices;
                double x0 = Math.Cos(a0) * radius, z0 = Math.Sin(a0) * radius;
                double x1 = Math.Cos(a1) * radius, z1 = Math.Sin(a1) * radius;

                points.Add(x0); points.Add(-h); points.Add(z0);
                points.Add(x1); points.Add(-h); points.Add(z1);
                points.Add(x1); points.Add(h); points.Add(z1);
                points.Add(x0); points.Add(h); points.Add(z0);
            }

            points.Add(0); points.Add(-h); points.Add(0);
            for (int i = 0; i < slices; i++)
            {
                double a = 2 * Math.PI * i / slices;
                points.Add(Math.Cos(a) * radius); points.Add(-h); points.Add(Math.Sin(a) * radius);
            }

            points.Add(0); points.Add(h); points.Add(0);
            for (int i = 0; i < slices; i++)
            {
                double a = 2 * Math.PI * i / slices;
                points.Add(Math.Cos(a) * radius); points.Add(h); points.Add(Math.Sin(a) * radius);
            }

            return points.ToArray();
        }

        private uint[] GenerateCylinderIndices(int slices)
        {
            var indices = new System.Collections.Generic.List<uint>(slices * 12);
            uint side = 0;
            for (uint i = 0; i < slices; i++)
            {
                indices.Add(side + i * 4);
                indices.Add(side + i * 4 + 2);
                indices.Add(side + i * 4 + 1);
                indices.Add(side + i * 4);
                indices.Add(side + i * 4 + 3);
                indices.Add(side + i * 4 + 2);
            }

            uint count = (uint)slices;
            uint bottomCenter = count * 4;
            for (uint i = 0; i < count; i++)
            {
                indices.Add(bottomCenter);
                indices.Add(bottomCenter + 1 + i);
                indices.Add(bottomCenter + 1 + (i + 1) % count);
            }

            uint topCenter = bottomCenter + 1 + count;
            for (uint i = 0; i < count; i++)
            {
                indices.Add(topCenter);
                indices.Add(topCenter + 1 + (i + 1) % count);
                indices.Add(topCenter + 1 + i);
            }

            return indices.ToArray();
        }

        private double[] GenerateSpherePoints(int stacks, int slices)
        {
            // Absolute diameters (no mesh transform exists to scale these).
            float rx = _width * 0.5f, ry = _height * 0.5f, rz = _depth * 0.5f;
            var points = new System.Collections.Generic.List<double>();
            for (int i = 0; i <= stacks; i++)
            {
                double phi = Math.PI * i / stacks;
                for (int j = 0; j <= slices; j++)
                {
                    double theta = 2 * Math.PI * j / slices;
                    points.Add(rx * Math.Sin(phi) * Math.Cos(theta));
                    points.Add(ry * Math.Cos(phi));
                    points.Add(rz * Math.Sin(phi) * Math.Sin(theta));
                }
            }
            return points.ToArray();
        }

        private uint[] GenerateSphereIndices(int stacks, int slices)
        {
            var indices = new System.Collections.Generic.List<uint>();
            for (int i = 0; i < stacks; i++)
            {
                for (int j = 0; j < slices; j++)
                {
                    uint first = (uint)(i * (slices + 1) + j);
                    uint second = (uint)(first + slices + 1);
                    // Outward-facing winding. The old order was inward, which
                    // was invisible under MonoGame's CullNone but made every
                    // sphere/capsule render inside-out on a back-face culled
                    // backend (NovaV2/Godot).
                    indices.Add(first); indices.Add(first + 1); indices.Add(second);
                    indices.Add(first + 1); indices.Add(second + 1); indices.Add(second);
                }
            }
            return indices.ToArray();
        }

        /// <summary>Absolute capsule: total height <see cref="_height"/>, cap
        /// radius from the smaller of width/depth (spherical caps, circular
        /// section). Rows run top pole→equator then equator→bottom pole; the
        /// band between the two equator rows is the cylinder wall, so the
        /// sphere strip indexing applies to the whole thing.</summary>
        private double[] GenerateCapsulePoints(int capStacks, int slices)
        {
            double r = Math.Min(_width, _depth) * 0.5;
            double h = Math.Max(_height, 1e-4);
            if (r > h * 0.5) r = h * 0.5;
            double straight = h * 0.5 - r; // half-length of the cylinder section

            var points = new System.Collections.Generic.List<double>();
            for (int i = 0; i <= capStacks; i++)
            {
                double phi = (Math.PI * 0.5) * i / capStacks;
                AddCapsuleRing(points, straight + r * Math.Cos(phi), r * Math.Sin(phi), slices);
            }
            for (int i = 0; i <= capStacks; i++)
            {
                double phi = (Math.PI * 0.5) + (Math.PI * 0.5) * i / capStacks;
                AddCapsuleRing(points, -straight + r * Math.Cos(phi), r * Math.Sin(phi), slices);
            }
            return points.ToArray();
        }

        private static void AddCapsuleRing(System.Collections.Generic.List<double> points, double y, double radial, int slices)
        {
            for (int j = 0; j <= slices; j++)
            {
                double theta = 2 * Math.PI * j / slices;
                points.Add(radial * Math.Cos(theta));
                points.Add(y);
                points.Add(radial * Math.Sin(theta));
            }
        }

        private uint[] GenerateCapsuleIndices(int capStacks, int slices)
            => GenerateSphereIndices(capStacks * 2 + 1, slices);

        public override IWorldElement BuildUI()
        {
            return new Element();
        }
        public override string ToString() =>
            $"Mesh(Shape:{Shape}, {Width:F2}x{Height:F2}x{Depth:F2})";
    }
}
