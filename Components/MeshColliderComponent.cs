using System;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;
using V12.Core.UI;

namespace V12.Components
{
    /// <summary>
    /// A mesh collider that finds its own source mesh: the first
    /// <see cref="IMeshRenderable"/> with triangles on this element, in
    /// component order. With <see cref="IncludeDescendants"/> (the default) it
    /// keeps looking depth-first through children when this element has no
    /// mesh of its own, which is the usual layout for an imported model:
    /// put it on the model root and it uses the first part mesh it finds.
    ///
    /// When the element carries a <see cref="PhysicsBodyComponent"/>, the
    /// physics system (<c>PhysicsLocomotionSystem</c>) builds the body from
    /// that mesh as a <see cref="MeshShape.Custom"/> body, posed in world
    /// space from this element's world transform. A mesh found on a
    /// descendant has the relative transform baked into its points, so it
    /// collides where it renders relative to this element; a mesh on this
    /// element itself is scaled by this element's world scale.
    ///
    /// This component takes precedence over <see cref="ColliderComponent"/>'s
    /// shape on the same element: if a mesh collider component is present,
    /// the body is a mesh body built from the resolved mesh. If no mesh is
    /// found anywhere it looks, the body falls back to the
    /// <see cref="ColliderComponent"/> shape (or a 1x2x1 box).
    ///
    /// Prefer it for static level geometry (walls, ramps, props). It uses
    /// only the first mesh found; for a multi-part model where every part
    /// must collide, put one on each part (or use the tree-wide
    /// <c>AddMeshColliders</c> helper in V12.Basic).
    /// </summary>
    [ComponentEntry("PHYSICS", "Mesh Collider", SingleInstance = true, SortOrder = 2, Icon = "mesh")]
    public class MeshColliderComponent : ComponentBase
    {
        private bool _isTrigger;
        private bool _includeDescendants = true;

        public override string Name        => "Mesh Collider";
        public override string Description => "Collision from the first mesh found on this element (or below it)";

        /// <summary>Trigger colliders do not produce a physics response; the
        /// backend raises overlap events instead.</summary>
        public bool IsTrigger
        {
            get => _isTrigger;
            set { if (_isTrigger != value) { _isTrigger = value; MarkDirty(); } }
        }

        /// <summary>When this element has no mesh of its own, keep searching
        /// depth-first through its children for the first mesh. Turn off to
        /// only ever use a mesh attached to this element itself.</summary>
        public bool IncludeDescendants
        {
            get => _includeDescendants;
            set { if (_includeDescendants != value) { _includeDescendants = value; MarkDirty(); } }
        }

        public MeshColliderComponent() { }

        public MeshColliderComponent(bool isTrigger = false, bool includeDescendants = true)
        {
            _isTrigger = isTrigger;
            _includeDescendants = includeDescendants;
        }

        /// <summary>
        /// Finds the first mesh with triangles this component would use:
        /// this element's components in attachment order first, then (when
        /// <see cref="IncludeDescendants"/> is set) descendants depth-first.
        /// A mesh renderer counts as its target mesh's geometry, since it
        /// delegates its points and indices to the sibling mesh component.
        /// </summary>
        public bool TryResolveMesh(out IMeshRenderable? mesh, out IWorldElement? sourceElement)
        {
            mesh = null;
            sourceElement = null;

            var owner = Owner;
            if (owner is null)
                return false;

            if (TryFindOnElement(owner, out mesh))
            {
                sourceElement = owner;
                return true;
            }

            if (_includeDescendants && TryFindInDescendants(owner, out mesh, out sourceElement))
                return true;

            mesh = null;
            sourceElement = null;
            return false;
        }

        private static bool TryFindInDescendants(IWorldElement element,
            out IMeshRenderable? mesh, out IWorldElement? sourceElement)
        {
            foreach (var child in element.Children)
            {
                if (TryFindOnElement(child, out mesh))
                {
                    sourceElement = child;
                    return true;
                }

                if (TryFindInDescendants(child, out mesh, out sourceElement))
                    return true;
            }

            mesh = null;
            sourceElement = null;
            return false;
        }

        private static bool TryFindOnElement(IWorldElement element, out IMeshRenderable? mesh)
        {
            foreach (var component in element.Components)
            {
                if (component is IMeshRenderable candidate && HasTriangles(candidate))
                {
                    mesh = candidate;
                    return true;
                }
            }

            mesh = null;
            return false;
        }

        internal static bool HasTriangles(IMeshRenderable? mesh)
            => mesh != null
               && mesh.MeshPoints is { Length: >= 3 }
               && mesh.Indices is { Length: >= 3 };

        /// <summary>Generate editable collider fields for the inspector,
        /// plus a read-only readout of the mesh that would be used.</summary>
        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Mesh Collider");
            inspector.Bool("Is Trigger", () => IsTrigger, v => IsTrigger = v);
            inspector.Bool("Include Descendants", () => IncludeDescendants, v => IncludeDescendants = v);

            if (TryResolveMesh(out var mesh, out var source))
            {
                inspector.ReadOnly("Source Element", source?.Name ?? "?");
                inspector.ReadOnly("Source Mesh", DescribeMesh(mesh));
                inspector.ReadOnly("Triangles", mesh!.Indices.Length / 3);
            }
            else
            {
                inspector.Warning("No mesh found on this element" +
                                  (_includeDescendants ? " or in its descendants." : ".") +
                                  " The physics body will fall back to its ColliderComponent shape.");
            }
        }

        private static string DescribeMesh(IMeshRenderable? mesh)
        {
            // A MeshRendererComponent's geometry is its target component's.
            if (mesh is V12.Components.Renderables.MeshRendererComponent renderer
                && renderer.Mesh is { } target)
                return target.GetType().Name;

            return mesh?.GetType().Name ?? "?";
        }

        public override IWorldElement BuildUI()
        {
            return new Element();
        }

        public override string ToString() =>
            $"MeshCollider(Trigger:{IsTrigger} Descendants:{IncludeDescendants})";
    }
}
