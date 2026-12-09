using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using V12.Core.Interfaces;

namespace V12.Core
{
    public class V12AssetResolver : IAssetResolver
    {
        private readonly ConcurrentDictionary<string, string> _mounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, IReadOnlyList<V12.Components.Renderables.ModelMaterial>> _modelMaterials
            = new(StringComparer.OrdinalIgnoreCase);

        public V12AssetResolver()
        {
            // Reserved per-user cache mount for extracted model textures. Write
            // it directly so it never becomes the default mount: a bare
            // v12:// path still resolves against game content.
            _mounts[V12.Components.Renderables.ModelLoader.TextureCacheMount] =
                V12.Components.Renderables.ModelLoader.TextureCacheRoot;
        }

        public IEnumerable<string> GetMountPaths() => _mounts.Values;

        /// <summary>
        /// Materials authored inside a model file, in file order. The model is
        /// imported once and the result is cached per resolved path, so a host
        /// can list what a <c>v12://</c> model offers (PBR values, texture slots)
        /// without importing it again. Returns an empty list when the asset is
        /// not a readable model.
        /// </summary>
        public IReadOnlyList<V12.Components.Renderables.ModelMaterial> GetModelMaterials(string uri)
        {
            if (string.IsNullOrWhiteSpace(uri))
                return Array.Empty<V12.Components.Renderables.ModelMaterial>();

            string resolved = Resolve(uri);
            if (_modelMaterials.TryGetValue(resolved, out var cached))
                return cached;

            IReadOnlyList<V12.Components.Renderables.ModelMaterial> materials;
            try
            {
                materials = V12.Components.Renderables.ModelLoader.Load(uri).Materials;
            }
            catch
            {
                materials = Array.Empty<V12.Components.Renderables.ModelMaterial>();
            }

            _modelMaterials[resolved] = materials;
            return materials;
        }

        /// <summary>Drops the cached material scan for one model, or all of them
        /// when <paramref name="uri"/> is null.</summary>
        public void ClearModelMaterials(string? uri = null)
        {
            if (uri is null)
            {
                _modelMaterials.Clear();
                return;
            }

            _modelMaterials.TryRemove(Resolve(uri), out _);
        }

        /// <summary>Resolve a v12:// path via the global asset resolver, or return the path unchanged.</summary>
        public static string ResolveGlobal(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("v12://", StringComparison.OrdinalIgnoreCase))
                return path;
            var resolver = GameRoot.Instance?.Registry?.Get<IAssetResolver>();
            return resolver != null ? resolver.Resolve(path) : path;
        }
        private string _defaultMount;

        public void Mount(string mountPoint, string physicalPath)
        {
            _mounts[mountPoint] = physicalPath;
            _defaultMount ??= mountPoint;
        }

        /// <summary>
        /// Make an already-mounted path the default root for bare
        /// <c>v12://textures/foo.png</c> URIs. Used by content-scene mounting.
        /// </summary>
        public void SetDefaultMount(string mountPoint)
        {
            if (!string.IsNullOrEmpty(mountPoint) && _mounts.ContainsKey(mountPoint))
                _defaultMount = mountPoint;
        }

        public void Unmount(string mountPoint)
        {
            _mounts.TryRemove(mountPoint, out _);
            if (_defaultMount == mountPoint)
                _defaultMount = null;
        }

        public string Resolve(string uri)
        {
            if (string.IsNullOrEmpty(uri))
                return uri;

            if (!uri.StartsWith("v12://", System.StringComparison.OrdinalIgnoreCase))
                return uri;

            string path = uri.Substring(6).TrimStart('/');

            int slashIndex = path.IndexOf('/');
            if (slashIndex > 0)
            {
                string mount = path.Substring(0, slashIndex);
                string local = path.Substring(slashIndex + 1);
                if (_mounts.TryGetValue(mount, out string basePath))
                    return Path.Combine(basePath, local);

                // First segment is not a registered mount: treat the whole
                // remaining path as relative to the default mount (the pack
                // root), so v12://textures/crate.png resolves from the root.
                if (_defaultMount != null && _mounts.TryGetValue(_defaultMount, out string defaultBase))
                    return Path.Combine(defaultBase, path);
            }
            else if (_defaultMount != null && _mounts.TryGetValue(_defaultMount, out string defaultPath))
            {
                return Path.Combine(defaultPath, path);
            }

            return uri;
        }

        /// <summary>Resolve a relative path (e.g. "textures/crate.png") against the default mount point.
        /// Returns the original path if no default mount is set.</summary>
        public string ResolveRelative(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath)) return relativePath;
            string cleanPath = StripResPrefix(relativePath);
            if (_defaultMount != null && _mounts.TryGetValue(_defaultMount, out string basePath))
            {
                var combined = Path.Combine(basePath, cleanPath);
                if (File.Exists(combined)) return combined;
            }
            // Fallback: try the first available mount
            foreach (var kv in _mounts)
            {
                var combined = Path.Combine(kv.Value, cleanPath);
                if (File.Exists(combined)) return combined;
            }
            return relativePath;
        }

        private static string StripResPrefix(string path)
        {
            if (path.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
                return path.Substring(6).TrimStart('/');
            return path;
        }

        public Stream Open(string uri)
        {
            string resolved = Resolve(uri);
            if (resolved == uri && !File.Exists(resolved))
                return null;
            return File.OpenRead(resolved);
        }
    }
}
