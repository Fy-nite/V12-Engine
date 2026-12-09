using System;
using V12.Core.Core.Interfaces;
using V12.Core.UI;

namespace V12.Components.Renderables
{
    /// <summary>
    /// Provenance metadata for an imported model tree. The import itself is an
    /// explicit operation (<see cref="ModelImporter.Import"/>): it creates the
    /// element hierarchy, the mesh components and the materials. This component
    /// only records where that tree came from and how it was imported, so it can
    /// be deleted without affecting any of the generated content.
    /// </summary>
    [ComponentEntry("RENDER", "Model", SingleInstance = true, SortOrder = 6, Icon = "asset")]
    public class ModelInstance : ComponentBase
    {
        private static readonly string[] ModelExtensions =
        {
            "glb", "gltf", "obj", "fbx", "dae", "ply", "stl", "3ds", "x", "off", "abc", "lwo", "ctm"
        };

        private string? _assetPath;
        private string? _modelName;

        /// <summary>Source model path: a <c>v12://</c> URI, a <c>res://</c>
        /// path, or a plain file path. Reimporting is an explicit operation;
        /// changing this field does not rebuild anything.</summary>
        public string? AssetPath
        {
            get => _assetPath;
            set
            {
                if (string.Equals(_assetPath, value, StringComparison.Ordinal))
                    return;
                _assetPath = value;
                MarkDirty();
            }
        }

        /// <summary>Name the model was imported under. Cosmetic: it keeps the
        /// tree identifiable after the file is renamed or moved.</summary>
        public string? ModelName
        {
            get => _modelName;
            set
            {
                if (string.Equals(_modelName, value, StringComparison.Ordinal))
                    return;
                _modelName = value;
                MarkDirty();
            }
        }

        /// <summary>Triplanar projection was requested for parts with no UV set
        /// when this tree was imported. Kept for reimport and inspection.</summary>
        public bool TriplanarFallback { get; set; } = true;

        /// <summary>Animation sample rate requested when this tree was imported.</summary>
        public float SampleRate { get; set; } = 30f;

        public ModelInstance() { }

        public ModelInstance(string assetPath)
        {
            if (string.IsNullOrWhiteSpace(assetPath))
                throw new ArgumentException("Asset path cannot be null or empty.", nameof(assetPath));

            _assetPath = assetPath;
            _modelName = System.IO.Path.GetFileNameWithoutExtension(assetPath);
        }

        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Model");
            inspector.AssetPath("Asset", () => AssetPath ?? "", v => AssetPath = v, ModelExtensions);
            inspector.String("Name", () => ModelName ?? "", v => ModelName = v);
            inspector.Bool("Triplanar Fallback", () => TriplanarFallback, v => TriplanarFallback = v);
            inspector.ReadOnly("Imported tree", "Edit the child elements directly");
        }

        public override string ToString() => $"ModelInstance({ModelName ?? AssetPath ?? "none"})";
    }
}
