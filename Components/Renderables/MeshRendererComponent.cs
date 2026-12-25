using Assimp;
using System;
using System.Numerics;
using MongoDB.Bson.Serialization.Attributes;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;

namespace V12.Components.Renderables
{
    /// <summary>
    /// Draws the mesh supplied by a sibling mesh component on the same
    /// element: <see cref="MeshComponent"/>, <see cref="StaticMesh"/> or a
    /// backend mesh like <c>BoxMesh</c>. The mesh component owns the geometry;
    /// this component is only the draw link, so a loaded model part is
    /// <c>StaticMesh</c> + <c>MeshRendererComponent</c> + <c>MaterialComponent</c>.
    /// </summary>
    [ComponentEntry("RENDER", "Mesh Renderer", SingleInstance = true, SortOrder = 2, Icon = "layer-group")]
    [ComponentAlias("MeshRenderer")]
    public class MeshRendererComponent : ComponentBase, IMeshRenderable
    {
        public override string Name { get => base.Name; set => base.Name = value; }
        public MeshRendererComponent() { }

        private IMeshRenderable _mesh;

        /// <summary>
        /// Name of the target mesh component on the same element. Set
        /// automatically when <see cref="Mesh"/> is assigned (e.g. during XML
        /// parsing). Used after network deserialization to re-link the
        /// reference, since <see cref="Mesh"/> is [BsonIgnore]d.
        /// </summary>
        public string? MeshTargetName { get; set; }

        /// <summary>
        /// Reference to a mesh component on the same element. Marked BsonIgnore
        /// because BSON cannot serialize interface-typed properties, and the
        /// mesh component is already serialized independently in the element's
        /// component list. <see cref="OnAttach"/> restores this reference.
        /// </summary>
        [BsonIgnore]
        public IMeshRenderable Mesh
        {
            get => _mesh ?? ResolveMesh();
            set
            {
                _mesh = value;
                // Capture the target component name for network round-trip.
                // Always overwrite so switching to an unnamed mesh cannot keep
                // a stale target name from the previous mesh.
                MeshTargetName = (value as IComponent)?.Name;
            }
        }

        /// <summary>Lazily finds the mesh component. XML may list the renderer
        /// before the mesh, so OnAttach alone cannot be relied on.</summary>
        private IMeshRenderable? ResolveMesh()
        {
            if (_mesh is not null)
                return _mesh;

            var owner = Owner;
            if (owner is null)
                return null;

            IMeshRenderable? fallback = null;
            foreach (var comp in owner.Components)
            {
                if (comp is not IMeshRenderable mr || comp is MeshRendererComponent)
                    continue;

                if (!string.IsNullOrEmpty(MeshTargetName)
                    && string.Equals(comp.Name, MeshTargetName, StringComparison.OrdinalIgnoreCase))
                {
                    _mesh = mr;
                    return mr;
                }

                fallback ??= mr;
            }

            _mesh = fallback;
            return fallback;
        }

        /// <summary>
        /// Restore the mesh reference after network deserialization by finding
        /// the matching mesh component on the same element. Uses
        /// <see cref="MeshTargetName"/> to locate the correct component, then
        /// falls back to the first non-renderer mesh on the element.
        /// </summary>
        public override void OnAttach(IWorldElement element)
        {
            base.OnAttach(element);
            // Resolve now when the mesh is already attached; the getter retries
            // later when XML lists the renderer first.
            _ = Mesh;
        }

        public double[] MeshPoints => Mesh?.MeshPoints ?? Array.Empty<double>();

        public uint[] Indices => Mesh?.Indices ?? Array.Empty<uint>();

        public double[]? MeshUvs => Mesh?.MeshUvs;

        public double[]? MeshNormals => Mesh?.MeshNormals;

        public double[]? MeshTangents => Mesh?.MeshTangents;

        public double[]? MeshColors => Mesh?.MeshColors;

        public Material Material => Mesh?.Material;

        public bool IsWorldLocked => true;

        public RenderType RenderType => Mesh?.RenderType ?? RenderType.Mesh;

        /// <summary>Meshes carry no transform of their own: placement lives on
        /// the element, so this is always identity.</summary>
        [BsonIgnore]
        public TRS LocalTransform => default;

        [BsonIgnore]
        public Matrix4x4 WorldTransform => Owner?.WorldTransform ?? Matrix4x4.Identity;

        public override IWorldElement BuildUI() => new Element();
    }
}
