using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;

namespace V12.Components.Renderables
{
    /// <summary>Options applied while a model file is turned into elements.</summary>
    public sealed class ModelImportOptions
    {
        /// <summary>Project textured parts that carry no UV set instead of
        /// sampling one texel.</summary>
        public bool TriplanarFallback { get; set; } = true;

        /// <summary>Animation sampling rate for skinned models.</summary>
        public float AnimationSampleRate { get; set; } = 30f;

        /// <summary>Add a <c>SkeletalPlayerComponent</c> beside the manager.</summary>
        public bool AddSkeletalPlayer { get; set; } = true;

        /// <summary>Start the first clip when one exists.</summary>
        public bool AutoPlayFirstClip { get; set; } = true;

        /// <summary>
        /// Give every imported static part a mesh collider
        /// (<see cref="ColliderComponent"/> with <see cref="MeshShape.Custom"/>),
        /// sized from the part's bounds. This only authors the collider; a body
        /// still comes from a <c>PhysicsBodyComponent</c> on the part. In game
        /// code, <c>modelRoot.AddMeshColliders(PhysicsBodyType.Static)</c> (V12.Basic)
        /// adds collider and body together and also works on models that were
        /// already imported without this option.
        /// </summary>
        public bool AddMeshColliders { get; set; }
    }

    /// <summary>
    /// Builds a skinned tree for a document. The engine cannot name the
    /// components in <c>V12.Skeletal</c>, so that assembly registers a builder
    /// and this interface is the seam.
    /// </summary>
    public interface IModelSkeletalBuilder
    {
        bool CanBuild(ModelDocument document);

        void Build(IWorldElement root, ModelDocument document, string assetPath, ModelImportOptions options);
    }

    /// <summary>Registry of optional skeletal tree builders.</summary>
    public static class ModelSkeletalBuilders
    {
        private static readonly List<IModelSkeletalBuilder> _builders = new();

        public static void Register(IModelSkeletalBuilder builder)
        {
            if (builder is null)
                return;
            lock (_builders)
            {
                if (!_builders.Contains(builder))
                    _builders.Add(builder);
            }
        }

        /// <summary>The first registered builder that accepts the document, or
        /// null when the skinned parts should be imported as static geometry.</summary>
        public static IModelSkeletalBuilder? Find(ModelDocument document)
        {
            lock (_builders)
            {
                foreach (var builder in _builders)
                    if (builder.CanBuild(document))
                        return builder;
            }
            return null;
        }
    }

    /// <summary>
    /// Turns a model file into ordinary scene content: nodes become elements,
    /// mesh parts become <see cref="StaticMesh"/> + <see cref="MeshRendererComponent"/>
    /// + <see cref="MaterialComponent"/>, and skinned models hand their parts to
    /// a registered <see cref="IModelSkeletalBuilder"/>.
    ///
    /// The result is persistent. <see cref="ModelInstance"/> on the root is only
    /// provenance metadata and can be deleted without touching the tree.
    /// </summary>
    public static class ModelImporter
    {
        public static Element Import(
            IWorldElement parent,
            string assetPath,
            ModelImportOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(parent);
            if (string.IsNullOrWhiteSpace(assetPath))
                throw new ArgumentException("Asset path cannot be empty.", nameof(assetPath));

            options ??= new ModelImportOptions();
            string name = Path.GetFileNameWithoutExtension(assetPath);
            if (string.IsNullOrWhiteSpace(name))
                name = "Model";

            var root = new Element(name);
            root.AddComponent(new ModelInstance(assetPath)
            {
                ModelName = name,
                TriplanarFallback = options.TriplanarFallback,
                SampleRate = options.AnimationSampleRate,
            });
            parent.AddChild(root);

            ModelDocument document;
            try
            {
                document = ModelLoader.Load(assetPath);
            }
            catch (Exception ex)
            {
                // Importing is content setup; a missing asset should leave the
                // slot in the scene with a clear log, not abort the caller.
                GameRoot.Log?.Error(ex, "[ModelImporter] Could not import '{Asset}'", assetPath);
                return root;
            }

            ApplyTransform(root, document.Root.LocalTransform);

            var skeletal = ModelSkeletalBuilders.Find(document);

            // With a skeletal builder the skinned parts belong to the manager;
            // without one they fall back to bind-pose static geometry.
            bool skipSkinned = skeletal is not null;
            foreach (var part in document.Root.Parts)
                CreateStaticPart(root, part, document, assetPath, options, skipSkinned);
            foreach (var child in document.Root.Children)
                BuildNode(child, root, document, assetPath, options, skipSkinned);

            skeletal?.Build(root, document, assetPath, options);
            return root;
        }

        private static void BuildNode(
            ModelNode node,
            IWorldElement parent,
            ModelDocument document,
            string assetPath,
            ModelImportOptions options,
            bool skipSkinned)
        {
            if (node.Parts.Count == 0 && node.Children.Count == 0)
                return;

            var element = new Element(string.IsNullOrWhiteSpace(node.Name) ? "Node" : node.Name);
            ApplyTransform(element, node.LocalTransform);
            parent.AddChild(element);

            foreach (var part in node.Parts)
                CreateStaticPart(element, part, document, assetPath, options, skipSkinned);
            foreach (var child in node.Children)
                BuildNode(child, element, document, assetPath, options, skipSkinned);
        }

        private static void CreateStaticPart(
            IWorldElement parent,
            ModelMeshPart part,
            ModelDocument document,
            string assetPath,
            ModelImportOptions options,
            bool skipSkinned)
        {
            if (skipSkinned && part.IsSkinned)
                return;

            var element = new Element(string.IsNullOrWhiteSpace(part.Name) ? "Mesh" : part.Name);
            element.AddComponent(new StaticMesh
            {
                SourcePath = assetPath,
                PartIndex = part.PartIndex,
                MeshPoints = part.Points,
                MeshUvs = part.Uvs,
                MeshNormals = part.Normals,
                MeshTangents = part.Tangents,
                Indices = part.Indices,
            });
            element.AddComponent(new MeshRendererComponent());

            if (options.AddMeshColliders)
            {
                var bounds = PartBounds(part.Points);
                element.AddComponent(ColliderComponent.ForMesh(bounds.X, bounds.Y, bounds.Z));
            }

            if (part.MaterialIndex >= 0 && part.MaterialIndex < document.Materials.Count)
            {
                var material = document.Materials[part.MaterialIndex];
                bool triplanar = options.TriplanarFallback && part.NeedsTriplanar;
                var component = MaterialComponent.FromModelMaterial(material, triplanar);
                component.MaterialName = material.Name;
                element.AddComponent(component);
            }

            parent.AddChild(element);
        }

        /// <summary>Size of a part's vertex bounds; <see cref="Vector3.One"/> when
    /// the part carries no vertices, so a collider fallback size still exists.</summary>
    private static Vector3 PartBounds(double[]? points)
    {
        if (points is null || points.Length < 3)
            return Vector3.One;

        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        for (int i = 0; i + 2 < points.Length; i += 3)
        {
            minX = Math.Min(minX, points[i]); maxX = Math.Max(maxX, points[i]);
            minY = Math.Min(minY, points[i + 1]); maxY = Math.Max(maxY, points[i + 1]);
            minZ = Math.Min(minZ, points[i + 2]); maxZ = Math.Max(maxZ, points[i + 2]);
        }

        return new Vector3(
            (float)Math.Max(maxX - minX, 0f),
            (float)Math.Max(maxY - minY, 0f),
            (float)Math.Max(maxZ - minZ, 0f));
    }

    /// <summary>Applies a model node matrix. A sheared/mirrored matrix
        /// cannot decompose to TRS; keep the translation so the part still
        /// lands in the right place.</summary>
        public static void ApplyTransform(IWorldElement element, Matrix4x4 local)
        {
            if (Matrix4x4.Decompose(local, out var scale, out var rotation, out var translation))
            {
                element.LocalTransform = new TRS(translation, rotation, scale);
                return;
            }

            element.LocalTransform = new TRS(
                new Vector3(local.M41, local.M42, local.M43),
                Quaternion.Identity,
                Vector3.One);
        }
    }
}
