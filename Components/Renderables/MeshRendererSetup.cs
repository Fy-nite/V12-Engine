using System;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;
using V12.Core.UI;

namespace V12.Components.Renderables
{
    /// <summary>
    /// Shared "Setup Mesh Renderer" action for mesh components. Attaches the
    /// draw link (<see cref="MeshRendererComponent"/>) pointing at the clicked
    /// mesh and a sibling <see cref="MaterialComponent"/> when the element has
    /// none, reusing existing components so the action is idempotent.
    /// </summary>
    public static class MeshRendererSetup
    {
        public const string ButtonLabel = "Setup Mesh Renderer";

        /// <summary>Adds the standard inspector button for this mesh component.</summary>
        public static void AddInspectorButton(IInspector inspector, ComponentBase meshComponent)
        {
            inspector.Separator();
            inspector.Button(ButtonLabel, () => Setup(meshComponent));
        }

        /// <summary>
        /// Ensures the mesh component's element has a <see cref="MeshRendererComponent"/>
        /// targeting this mesh and a <see cref="MaterialComponent"/>. Returns the
        /// renderer, or null when the mesh component is not attached to an element.
        /// </summary>
        public static MeshRendererComponent? Setup(ComponentBase meshComponent)
        {
            ArgumentNullException.ThrowIfNull(meshComponent);
            if (meshComponent is not IMeshRenderable mesh)
                throw new ArgumentException(
                    $"'{meshComponent.GetType().Name}' is not a mesh renderable.", nameof(meshComponent));

            var owner = meshComponent.Owner;
            if (owner is null)
                return null;

            // A stable target name lets MeshRendererComponent re-link this exact
            // mesh after a save/load or network round-trip when the element owns
            // more than one mesh component.
            EnsureUniqueName(owner, meshComponent);

            var renderer = owner.GetComponent<MeshRendererComponent>();
            if (renderer is null)
            {
                renderer = new MeshRendererComponent { Mesh = mesh };
                owner.AddComponent(renderer);
            }
            else
            {
                renderer.Mesh = mesh;
            }
            renderer.MeshTargetName = meshComponent.Name;

            if (owner.GetComponent<MaterialComponent>() is null)
                owner.AddComponent(new MaterialComponent());

            if (owner is Element element)
                element.MarkDirty();
            else
                GameRoot.Instance?.MarkRenderDirty();

            return renderer;
        }

        private static void EnsureUniqueName(IWorldElement owner, ComponentBase meshComponent)
        {
            if (!string.IsNullOrWhiteSpace(meshComponent.Name))
                return;

            string baseName = meshComponent.GetType().Name;
            string name = baseName;
            int suffix = 2;
            while (NameTaken(owner, meshComponent, name))
                name = $"{baseName}{suffix++}";
            meshComponent.Name = name;
        }

        private static bool NameTaken(IWorldElement owner, ComponentBase meshComponent, string name)
        {
            foreach (var component in owner.Components)
            {
                if (ReferenceEquals(component, meshComponent)) continue;
                if (string.Equals(component.Name, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
